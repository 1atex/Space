'use strict'
// A workspace groups ordinary ACL-protected virtual folders. IDs and names come
// from the authenticated profile. Never infer membership by splitting a path.
const SpaceUI=(()=>{
 let id='',tab='members',space=null,people=[],invites=[],drops=[],dropError=''
 const link=key=>'#spaces/'+encodeURIComponent(key)
 const group=key=>me.folders.filter(f=>f.workspaceId===key)
 const here=()=>me.folders.find(f=>f.name===path.split('/')[1]&&f.workspaceId)
 const jump=(hash,name)=>'<a href="'+hash+'">'+esc(name)+'</a>'
 function reset(){
  id='';tab='members';space=null;people=[];invites=[];drops=[];dropError=''
 }
 function route(hash){
  const found=/^spaces(?:\/([0-9a-f]{24}))?$/.exec(hash)
  if(!found)return false
  if(id!==(found[1]||''))reset()
  id=found[1]||''
  return true
 }
 const hint=()=>!id?tr('Поиск пространств'):me.owner&&tab==='members'?tr('Найти участника'):tr('Поиск')
 function folders(){
  const all=new Map()
  for(const f of me.folders){
   if(!f.workspaceId)continue
   if(!all.has(f.workspaceId))all.set(f.workspaceId,{id:f.workspaceId,name:f.workspaceName,parts:[]})
   all.get(f.workspaceId).parts.push(f)
  }
  return [...all.values()]
 }
 function pills(fs){
  const found=new Map()
  for(const f of fs)if(f.workspaceId)found.set(f.workspaceId,{name:f.workspaceName,workspace:true})
  return [...fs.filter(f=>!f.workspaceId),...found.values()]
 }
 function memberships(fs){
  return !fs.length?'':'<h3>'+tr('Пространства')+'</h3>'+notice(tr('Личные папки и доступ к материалам меняются внутри пространства.'))+fs.filter(f=>f.kind==='ready').map(f=>'<a class="flat" href="'+link(f.workspaceId)+'">'+icon('layout-grid')+esc(f.workspaceName)+icon('chevron-right')+'</a>').join('')
 }
 const folderName=f=>f.kind==='ready'?tr('Готовое'):f.kind==='inbox'?tr('Входящие'):me.owner?f.personalUser:tr('Мои исходники')
 function trail(){
  const f=here()
  if(!f)return ''
  let location='/'+f.name
  return jump(link(f.workspaceId),f.workspaceName)+icon('chevron-right')+jump(folderLink(location),folderName(f))+
    path.split('/').slice(2).map(s=>{location+='/'+s;return icon('chevron-right')+jump(folderLink(location),s)}).join('')
 }
 function stamp(name){
  return '<span class="ws-stamp" aria-hidden="true">'+icon('layout-grid')+'</span>'
 }
 function cards(ok){
  const projects=folders().filter(s=>ok([s.name,...s.parts.map(folderName)].join(' '))).map(s=>{
   const personal=s.parts.filter(f=>f.kind==='personal')
   const used=s.parts.reduce((n,f)=>n+f.usedBytes,0)
   const note=me.owner?tr('Личных папок ·')+' '+personal.length:tr('Мои исходники и Готовое')
   return '<a href="'+link(s.id)+'" class="ws-card">'+stamp(s.name)+'<span class="grow"><strong>'+esc(s.name)+'</strong><small>'+note+'</small></span><span class="ws-size">'+size(used)+'</span>'+icon('chevron-right')+'</a>'
  }).join('')
  return projects?'<div class="ws-grid">'+projects+'</div>':''
 }
 function rootCards(ok,q){
  const projects=cards(ok)
  if(!projects&&(!me.owner||q))return ''
  const add=me.owner?act('ws-create','plus',tr('Создать пространство'),'outline'):''
  return '<section class="ws-root"><div class="ws-head"><h2><a href="#spaces">'+tr('Пространства')+icon('chevron-right')+'</a></h2>'+add+'</div>'+
    (projects||notice(tr('У каждого участника своя папка для загрузки. Вы выбираете, что увидит вся группа.')))+'</section>'
 }
 function intro(){
  return '<section class="ws-intro">'+stamp('Veldisk')+'<h2>'+tr('Одна ссылка для всей группы')+'</h2>'+notice(tr('Каждый получит личную папку для исходников. Вы соберёте материалы и опубликуете выбранные файлы в общей папке «Готовое».'))+'</section>'
 }
 async function load(version){
  if(!id)return title(tr('Пространства'),me.owner?act('ws-create','plus',tr('Создать пространство'),'primary'):'')+'<div id="rows"></div>'
  if(me.owner){
   const [list,team,drop]=await Promise.all([api('workspaces'),api('people'),api('drops').catch(e=>({error:e.message}))])
   if(version!==seq||!me)return ''
   space=list.items.find(s=>s.id===id)
   if(!space)throw Error(tr('Пространство недоступно.'))
   people=team.members.filter(m=>!m.owner)
   invites=team.invites.filter(v=>v.workspaceId===id)
   drops=(drop.items||[]).filter(v=>v.workspaceId===id)
   dropError=drop.error||''
  }else{
   space=folders().find(s=>s.id===id)
   if(!space)throw Error(tr('Нет доступа к этому пространству.'))
  }
  document.title=space.name+' · Veldisk'
  const controls=me.owner?act('ws-drop','inbox',tr('Сбор файлов'),'outline')+act('ws-invite','user-plus',tr('Пригласить'),'primary'):''
  return title(jump('#spaces',tr('Пространства'))+icon('chevron-right')+'<span>'+esc(space.name)+'</span>',controls)+'<div id="rows"></div>'
 }
 function mainFolder(f){
  const ready=f.kind==='ready',inbox=f.kind==='inbox'
  const description=ready?(me.owner?tr('Для всей группы · только чтение'):tr('Материалы для всей группы')):inbox?tr('Загрузки по ссылке без входа'):tr('Доступны только вам и владельцу')
  const style=ready?'ws-ready':inbox?'ws-inbox':'ws-mine'
  return '<a class="ws-folder '+style+'" href="'+folderLink('/'+f.name)+'"><div><b>'+icon(ready?'circle-check':inbox?'inbox':'lock-keyhole')+'</b><span class="grow"><strong>'+esc(folderName(f))+'</strong><small>'+description+'</small></span>'+icon('chevron-right')+'</div>'+meter(f.usedBytes,f.quotaBytes)+'</a>'
 }
 function workspaceTabs(){
  const buttons=[['members',tr('Личные папки'),space.members?.length||0],['invites',tr('Приглашения'),invites.length],['drops',tr('Сбор файлов'),drops.length]]
  return '<div class="ws-tabs" role="group" aria-label="'+tr('Разделы пространства')+'">'+buttons.map(([key,label,count])=>'<button type="button" aria-pressed="'+(tab===key)+'" data-do="ws-tab:'+key+'">'+label+(count?' <span>'+count+'</span>':'')+'</button>').join('')+'</div>'
 }
 function members(ok,q){
  const personal=new Map(group(id).filter(f=>f.kind==='personal').map(f=>[f.id,f]))
  const members=space.members||[]
  const list=members.map((m,i)=>{
   if(!ok(m.username))return ''
   const f=personal.get(m.folderId)
   const inside='<b>'+icon('folder')+'</b><span class="grow"><strong>'+esc(m.username)+'</strong><small>'+(f?size(f.usedBytes)+' '+tr('из')+' '+size(f.quotaBytes):tr('Папка ещё не подключена'))+'</small></span>'
   const item=f?'<a class="entry" href="'+folderLink('/'+f.name)+'">'+inside+'</a>':'<div class="entry">'+inside+'</div>'
   return '<div class="row ws-person">'+item+(m.active?'':'<small class="ws-off">'+tr('Отключён')+'</small>')+act('ws-person:'+i,m.active?'settings':'user-round-plus',m.active?tr('Изменить доступ ·')+' '+m.username:tr('Вернуть доступ ·')+' '+m.username)+'</div>'
  }).join('')
  const existing=people.filter(p=>!members.some(m=>m.username===p.username&&m.active))
  const add=existing.length?act('ws-existing','user-round-plus',tr('Добавить с диска'),'outline'):''
  return '<div class="ws-head">'+notice(tr('Участники видят только свои исходники и «Готовое».'))+add+'</div>'+
   (list||(q?empty('search',tr('Участник не найден'),tr('Проверьте логин.')):empty('users-round',tr('Здесь появятся личные папки'),tr('Пригласите группу по одной ссылке или добавьте участника с диска.'))))
 }
 function inviteRows(ok,q){
  const list=invites.map((v,i)=>!ok(v.label)?'':'<div class="row"><b>'+icon('user-plus')+'</b><div class="grow"><strong>'+esc(v.label)+'</strong><small>'+(v.expiresAt<=Date.now()?tr('Истекло'):v.used===v.limit?tr('Мест нет'):tr('До')+' '+date(v.expiresAt))+' · '+v.used+' '+tr('из')+' '+v.limit+'</small></div>'+act('ws-revoke:'+i,'link-2-off',tr('Закрыть приглашение'))+'</div>').join('')
  return list||empty(q?'search':'user-plus',q?tr('Приглашений не найдено'):tr('Приглашений пока нет'),q?tr('Попробуйте другое название.'):tr('Нажмите «Пригласить», чтобы создать общую ссылку на регистрацию.'))
 }
 function dropRows(ok,q){
  if(dropError)return notice(dropError)+act('refresh','refresh-cw',tr('Попробовать ещё раз'),'outline')
  const list=drops.map((d,i)=>{
   const label=tr('Сдать файлы ·')+' '+(drops.length-i),summary=tr('До')+' '+date(d.expiresAt)+' '+tr('· Файлов')+' '+d.files+' · '+size(d.usedBytes)+' '+tr('из')+' '+size(d.quotaBytes)
   if(!ok(label+' '+summary))return ''
   const lead=d.grouped?act('ws-dropreport:'+i,'users-round',tr('Кто отправил файлы')):'<b>'+icon('inbox')+'</b>'
   return '<div class="row share-row">'+lead+'<div class="grow"><strong>'+label+'</strong><small>'+summary+'</small></div>'+act('ws-copy:'+i,'copy',tr('Скопировать ссылку'))+act('ws-dropclose:'+i,'link-2-off',tr('Закрыть ссылку'))+'</div>'
  }).join('')
  return notice(tr('Гости загружают файлы без регистрации. Содержимое «Входящих» видите только вы.'))+(list||empty(q?'search':'inbox',q?tr('Ссылок не найдено'):tr('Нет активных ссылок'),q?tr('Измените запрос.'):tr('Нажмите «Сбор файлов», чтобы открыть приём материалов с телефона или компьютера.')))
 }
 function renderRows(ok,q){
  if(!id)return cards(ok)||(!q&&me.owner?intro():'')
  const folders=group(id).filter(f=>!me.owner||f.kind!=='personal').sort((a,b)=>a.kind===b.kind?0:a.kind===(me.owner?'ready':'personal')?-1:1)
  const visible=folders.filter(f=>me.owner||ok(folderName(f)))
  const overview=visible.length?'<div class="ws-folders">'+visible.map(mainFolder).join('')+'</div>':''
  return overview+(me.owner?workspaceTabs()+(tab==='members'?members(ok,q):tab==='invites'?inviteRows(ok,q):dropRows(ok,q)):'')
 }
 function number(label,key,value,max=10240){
  return '<label>'+label+'<input type="number" min="1" max="'+max+'" name="'+key+'" value="'+value+'" required></label>'
 }
 function create(){
  modal(tr('Новое пространство'),'<label>'+tr('Название')+'<input name="name" required maxlength="60" placeholder="'+tr('Например, Съёмка')+'"></label>'+
   '<h3>'+tr('Лимиты папок, ГиБ')+'</h3><div class="ws-limits">'+number(tr('Готовое'),'readyGiB',10)+number(tr('Входящие'),'inboxGiB',10)+number(tr('На человека'),'personalGiB',3)+'</div>'+
   notice(tr('В «Готовом» участники смогут смотреть и скачивать файлы. Во «Входящие» можно собрать материалы без регистрации. Лимиты не резервируют место на диске.')),tr('Создать пространство'),async d=>{
    const name=d.name.trim()
    if(!name||name.includes('·')||new TextEncoder().encode(name).length>180)throw Error(tr('Укажите короткое название без символа «·».'))
    const result=await api('workspace-create',{name,readyGiB:+d.readyGiB,inboxGiB:+d.inboxGiB,personalGiB:+d.personalGiB})
    dlg.close()
    me=await api('profile')
    location.hash=link(result.id)
   })
 }
 function inviteGroup(){
  const target=id
  modal(tr('Пригласить в «')+space.name+'»','<label>'+tr('Название приглашения')+'<input name="label" value="'+esc(space.name)+'" maxlength="100" required></label>'+
   '<div class="pair">'+number(tr('Мест'),'limit',40,1000)+duration+'</div>'+'<p id="ws-estimate" class="muted" aria-live="polite"></p>'+notice(tr('Каждый получит личную папку и доступ к «Готовому» для чтения. Квоты не резервируют место на диске.'))+
   (people.some(p=>!space.members?.some(m=>m.username===p.username&&m.active))?act('ws-existing','user-round-plus',tr('Добавить с диска'),'flat'):''),
   tr('Создать ссылку'),async d=>{
    const result=await api('invite',{workspaceId:target,label:d.label.trim(),days:+d.days,limit:+d.limit})
    if(id!==target||!me?.owner)return
    tab='invites'
    present(location.origin+'/space/#join='+result.token,true)
    await render()
   })
  const limit=$('dialog [name=limit]'),estimate=$('#ws-estimate')
  const plural=new Intl.PluralRules(SpaceLang.locale)
  const seats={one:tr('место'),few:tr('места'),many:tr('мест'),other:tr('мест')}
  limit.oninput=()=>{
   const n=limit.valueAsNumber,quota=space.personalGiB
   estimate.textContent=limit.validity.valid?tr('Лимит на человека —')+' '+quota+' '+tr('ГиБ. На')+' '+n+' '+seats[plural.select(n)]+' '+tr('— до')+' '+(n*quota).toLocaleString(SpaceLang.locale)+' '+tr('ГиБ.'):tr('Укажите от 1 до 1000 мест.')
  }
  limit.oninput()
 }
 async function membership(username,active){
  await api('workspace-member',{workspaceId:id,username,active})
  dlg.close()
  me=await api('profile')
  tab='members'
  await render()
  toast(active?tr('Доступ открыт ·')+' '+username:tr('Доступ закрыт ·')+' '+username)
 }
 function add(){
  const existing=people.filter(p=>!space.members?.some(m=>m.username===p.username&&m.active))
  if(!existing.length)return
  modal(tr('Добавить с диска'),'<label>'+tr('Участник')+'<select name="username" required>'+existing.map(p=>'<option>'+esc(p.username)+'</option>').join('')+'</select></label>'+
    notice(tr('Участник получит доступ к «Готовому» и своей личной папке в пространстве «')+space.name+tr('». Если он уже участвовал, вернётся доступ к прежним файлам.')),tr('Открыть доступ'),d=>membership(d.username,true))
 }
 function person(m){
  modal(m.username,m.active?notice(tr('Отключить участника от пространства «')+space.name+tr('»? Файлы останутся у владельца. Другие папки диска не изменятся.')):
     notice(tr('Вернуть доступ к личным файлам и папке «Готовое» в пространстве «')+space.name+'»?'),m.active?tr('Отключить от пространства'):tr('Вернуть доступ'),()=>membership(m.username,!m.active))
  if(m.active)$('dialog [type=submit]').classList.add('danger')
 }
 function accept(){
  const target=id
  modal(tr('Сбор файлов'),'<div class="pair">'+number(tr('Лимит, ГиБ'),'gib',Math.min(5,space.inboxGiB),space.inboxGiB)+duration+'</div>'+SharedUI.collectMode()+
   notice(tr('Гости смогут отправлять файлы по ссылке без регистрации. Файлы появятся во «Входящих» пространства «')+space.name+tr('». Увидеть или заменить чужие файлы гости не смогут.'))+
   notice(tr('Лимит общий для всех отправителей по этой ссылке. Вся папка «Входящие» вмещает до')+' '+space.inboxGiB+' '+tr('ГиБ.')),tr('Создать ссылку'),async d=>{
    const result=await api('drop-create',{workspaceId:target,days:+d.days,gib:+d.gib,grouped:d.mode==='grouped'})
    if(id!==target||!me?.owner)return
    tab='drops'
    const address=location.origin+result.url
    modal(tr('Ссылка «Сдать файлы»'),notice(tr('Действует до')+' '+date(result.expiresAt)+tr('. Передайте ссылку тем, кто будет загружать файлы.'))+'<input readonly aria-label="'+tr('Ссылка')+'" value="'+esc(address)+'">'+act('clipboard','copy',tr('Скопировать ссылку'),'primary'))
    $('dialog input').select()
    copy(address).catch(()=>{})
    await render()
   })
 }
 function publishButton(f,i,dialog=false){
  if(!me.owner||f.dir||!['inbox','personal'].includes(here()?.kind))return ''
  return act('ws-publish:'+i,'arrow-up-right',tr('В Готовое'),dialog?'flat':'ws-publish')
 }
 function publish(f){
  const origin=here()
  if(!origin||!['inbox','personal'].includes(origin.kind)||f.dir)return
  const destination=group(origin.workspaceId).find(x=>x.kind==='ready')
  if(!destination)throw Error(tr('Обновите список папок и повторите попытку.'))
  const source=path+'/'+f.name
  modal(tr('Скопировать в «Готовое»?'),'<label>'+tr('Имя файла')+'<input name="name" required maxlength="255" value="'+esc(f.name)+'"></label>'+
    notice(tr('Файл увидят все участники пространства «')+origin.workspaceName+tr('». Исходник останется на месте. Если имя занято, выберите другое.')),tr('Скопировать'),async d=>{
      const name=d.name.trim()
      if(!name||name==='.'||name==='..'||/[\\/:*?"<>|]/.test(name))throw Error(tr('Укажите допустимое имя файла.'))
      if(restoring)throw Error(tr('Дождитесь окончания операции с файлом.'))
      const box=$('#working')
      restoring=true
      box.textContent=tr('Копируем')+' '+name
      box.hidden=false
      const submit=$('dialog [type=submit]')
      submit.textContent=tr('Копируем…')
      try{
       await api('workspace-publish',{path:source,to:'/'+destination.name+'/'+name})
       if(submit.isConnected)dlg.close()
       toast(tr('Скопировано в «Готовое» ·')+' '+name)
      }finally{restoring=false;box.hidden=true;box.replaceChildren();submit.textContent=tr('Скопировать')}
    })
  $('dialog input').select()
 }
 async function action(op,n){
  if(!me?.owner)return
  switch(op){
  case 'ws-create':return create()
  case 'ws-publish':return publish(items[n])
  case 'ws-tab':
   tab=n
   $('.find input').placeholder=hint()
   $('.find input').value=''
   rows();break
  case 'ws-invite':return inviteGroup()
  case 'ws-existing':return add()
  case 'ws-person':return person(space.members[n])
  case 'ws-revoke':return confirmAct(tr('Закрыть приглашение?'),invites[n].label+' '+tr('· Подключённые участники сохранят доступ.'),tr('Закрыть приглашение'),'revoke',{id:invites[n].id})
  case 'ws-drop':return accept()
  case 'ws-dropreport':return SharedUI.report(drops[n])
  case 'ws-copy':return copy(location.origin+drops[n].url)
  case 'ws-dropclose':return confirmAct(tr('Закрыть сбор файлов?'),tr('Эта ссылка перестанет принимать новые файлы. Полученные материалы останутся во «Входящих».'),tr('Закрыть ссылку'),'drop-revoke',{id:drops[n].id})
  }
 }
 function restoreTab(value){
  if(id&&me.owner&&['members','invites','drops'].includes(value))tab=value
 }
 return {currentTab:()=>tab,restoreTab,reset,route,link,hint,pills,memberships,trail,folderName,rootCards,load,rows:renderRows,publishButton,action}
})()
