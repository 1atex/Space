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
 const hint=()=>!id?'Поиск пространств':me.owner&&tab==='members'?'Найти участника':'Поиск'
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
  return !fs.length?'':'<h3>Пространства</h3>'+notice('Личные папки и доступ к материалам меняются внутри пространства.')+fs.filter(f=>f.kind==='ready').map(f=>'<a class="flat" href="'+link(f.workspaceId)+'">'+icon('layout-grid')+esc(f.workspaceName)+icon('chevron-right')+'</a>').join('')
 }
 const folderName=f=>f.kind==='ready'?'Готовое':f.kind==='inbox'?'Входящие':me.owner?f.personalUser:'Мои исходники'
 function trail(){
  const f=here()
  if(!f)return ''
  let location='/'+f.name
  return jump(link(f.workspaceId),f.workspaceName)+icon('chevron-right')+jump(folderLink(location),folderName(f))+
    path.split('/').slice(2).map(s=>{location+='/'+s;return icon('chevron-right')+jump(folderLink(location),s)}).join('')
 }
 function stamp(name){
  const color=Array.from(name).reduce((n,s)=>n+s.codePointAt(0),0)%4
  return '<span class="ws-stamp hue-'+color+'" aria-hidden="true"><i></i></span>'
 }
 function cards(ok){
  const projects=folders().filter(s=>ok([s.name,...s.parts.map(folderName)].join(' '))).map(s=>{
   const personal=s.parts.filter(f=>f.kind==='personal')
   const used=s.parts.reduce((n,f)=>n+f.usedBytes,0)
   const note=me.owner?'Личных папок · '+personal.length:'Мои исходники и Готовое'
   return '<a href="'+link(s.id)+'" class="ws-card">'+stamp(s.name)+'<span class="grow"><strong>'+esc(s.name)+'</strong><small>'+note+'</small></span><span class="ws-size">'+size(used)+'</span>'+icon('chevron-right')+'</a>'
  }).join('')
  return projects?'<div class="ws-grid">'+projects+'</div>':''
 }
 function rootCards(ok,q){
  const projects=cards(ok)
  if(!projects&&(!me.owner||q))return ''
  const add=me.owner?act('ws-create','plus','Создать пространство','outline'):''
  return '<section class="ws-root"><div class="ws-head"><h2><a href="#spaces">Пространства'+icon('chevron-right')+'</a></h2>'+add+'</div>'+
    (projects||notice('У каждого участника своя папка для загрузки. Вы выбираете, что увидит вся группа.'))+'</section>'
 }
 function intro(){
  return '<section class="ws-intro">'+stamp('Space')+'<h2>Одна ссылка для всей группы</h2>'+notice('Каждый получит личную папку для исходников. Вы соберёте материалы и опубликуете выбранные файлы в общей папке «Готовое».')+'</section>'
 }
 async function load(version){
  if(!id)return title('Пространства',me.owner?act('ws-create','plus','Создать пространство','primary'):'')+'<div id="rows"></div>'
  if(me.owner){
   const [list,team,drop]=await Promise.all([api('workspaces'),api('people'),api('drops').catch(e=>({error:e.message}))])
   if(version!==seq||!me)return ''
   space=list.items.find(s=>s.id===id)
   if(!space)throw Error('Пространство недоступно.')
   people=team.members.filter(m=>!m.owner)
   invites=team.invites.filter(v=>v.workspaceId===id)
   drops=(drop.items||[]).filter(v=>v.workspaceId===id)
   dropError=drop.error||''
  }else{
   space=folders().find(s=>s.id===id)
   if(!space)throw Error('Нет доступа к этому пространству.')
  }
  document.title=space.name+' · Space'
  const controls=me.owner?act('ws-drop','inbox','Сбор файлов','outline')+act('ws-invite','user-plus','Пригласить','primary'):''
  return title(jump('#spaces','Пространства')+icon('chevron-right')+'<span>'+esc(space.name)+'</span>',controls)+'<div id="rows"></div>'
 }
 function mainFolder(f){
  const ready=f.kind==='ready',inbox=f.kind==='inbox'
  const description=ready?(me.owner?'Для всей группы · только чтение':'Материалы для всей группы'):inbox?'Загрузки по ссылке без входа':'Доступны только вам и владельцу'
  const style=ready?'ws-ready':inbox?'ws-inbox':'ws-mine'
  return '<a class="ws-folder '+style+'" href="'+folderLink('/'+f.name)+'"><div><b>'+icon(ready?'circle-check':inbox?'inbox':'lock-keyhole')+'</b><span class="grow"><strong>'+esc(folderName(f))+'</strong><small>'+description+'</small></span>'+icon('chevron-right')+'</div>'+meter(f.usedBytes,f.quotaBytes)+'</a>'
 }
 function workspaceTabs(){
  const buttons=[['members','Личные папки',space.members?.length||0],['invites','Приглашения',invites.length],['drops','Сбор файлов',drops.length]]
  return '<div class="ws-tabs" role="group" aria-label="Разделы пространства">'+buttons.map(([key,label,count])=>'<button type="button" aria-pressed="'+(tab===key)+'" data-do="ws-tab:'+key+'">'+label+(count?' <span>'+count+'</span>':'')+'</button>').join('')+'</div>'
 }
 function members(ok,q){
  const personal=new Map(group(id).filter(f=>f.kind==='personal').map(f=>[f.id,f]))
  const members=space.members||[]
  const list=members.map((m,i)=>{
   if(!ok(m.username))return ''
   const f=personal.get(m.folderId)
   const inside='<b>'+icon('folder')+'</b><span class="grow"><strong>'+esc(m.username)+'</strong><small>'+(f?size(f.usedBytes)+' из '+size(f.quotaBytes):'Папка ещё не подключена')+'</small></span>'
   const item=f?'<a class="entry" href="'+folderLink('/'+f.name)+'">'+inside+'</a>':'<div class="entry">'+inside+'</div>'
   return '<div class="row ws-person">'+item+(m.active?'':'<small class="ws-off">Отключён</small>')+act('ws-person:'+i,m.active?'settings':'user-round-plus',m.active?'Изменить доступ · '+m.username:'Вернуть доступ · '+m.username)+'</div>'
  }).join('')
  const existing=people.filter(p=>!members.some(m=>m.username===p.username&&m.active))
  const add=existing.length?act('ws-existing','user-round-plus','Добавить с диска','outline'):''
  return '<div class="ws-head">'+notice('Участники видят только свои исходники и «Готовое».')+add+'</div>'+
   (list||(q?empty('search','Участник не найден','Проверьте логин.'):empty('users-round','Здесь появятся личные папки','Пригласите группу по одной ссылке или добавьте участника с диска.')))
 }
 function inviteRows(ok,q){
  const list=invites.map((v,i)=>!ok(v.label)?'':'<div class="row"><b>'+icon('user-plus')+'</b><div class="grow"><strong>'+esc(v.label)+'</strong><small>'+(v.expiresAt<=Date.now()?'Истекло':v.used===v.limit?'Мест нет':'До '+date(v.expiresAt))+' · '+v.used+' из '+v.limit+'</small></div>'+act('ws-revoke:'+i,'link-2-off','Закрыть приглашение')+'</div>').join('')
  return list||empty(q?'search':'user-plus',q?'Приглашений не найдено':'Приглашений пока нет',q?'Попробуйте другое название.':'Нажмите «Пригласить», чтобы создать общую ссылку на регистрацию.')
 }
 function dropRows(ok,q){
  if(dropError)return notice(dropError)+act('refresh','refresh-cw','Попробовать ещё раз','outline')
  const list=drops.map((d,i)=>{
   const label='Сдать файлы · '+(drops.length-i),summary='До '+date(d.expiresAt)+' · Файлов '+d.files+' · '+size(d.usedBytes)+' из '+size(d.quotaBytes)
   if(!ok(label+' '+summary))return ''
   return '<div class="row share-row"><b>'+icon('inbox')+'</b><div class="grow"><strong>'+label+'</strong><small>'+summary+'</small></div>'+act('ws-copy:'+i,'copy','Скопировать ссылку')+act('ws-dropclose:'+i,'link-2-off','Закрыть ссылку')+'</div>'
  }).join('')
  return notice('Гости загружают файлы без регистрации. Содержимое «Входящих» видите только вы.')+(list||empty(q?'search':'inbox',q?'Ссылок не найдено':'Нет активных ссылок',q?'Измените запрос.':'Нажмите «Сбор файлов», чтобы открыть приём материалов с телефона или компьютера.'))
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
  modal('Новое пространство','<label>Название<input name="name" required maxlength="60" placeholder="Например, Съёмка"></label>'+
   '<h3>Лимиты папок, ГиБ</h3><div class="ws-limits">'+number('Готовое','readyGiB',10)+number('Входящие','inboxGiB',10)+number('На человека','personalGiB',3)+'</div>'+
   notice('В «Готовом» участники смогут смотреть и скачивать файлы. Во «Входящие» можно собрать материалы без регистрации. Лимиты не резервируют место на диске.'),'Создать пространство',async d=>{
    const name=d.name.trim()
    if(!name||name.includes('·')||new TextEncoder().encode(name).length>180)throw Error('Укажите короткое название без символа «·».')
    const result=await api('workspace-create',{name,readyGiB:+d.readyGiB,inboxGiB:+d.inboxGiB,personalGiB:+d.personalGiB})
    dlg.close()
    me=await api('profile')
    location.hash=link(result.id)
   })
 }
 function inviteGroup(){
  const target=id
  modal('Пригласить в «'+space.name+'»','<label>Название приглашения<input name="label" value="'+esc(space.name)+'" maxlength="100" required></label>'+
   '<div class="pair">'+number('Мест','limit',40,1000)+duration+'</div>'+'<p id="ws-estimate" class="muted" aria-live="polite"></p>'+notice('Каждый получит личную папку и доступ к «Готовому» для чтения. Квоты не резервируют место на диске.')+
   (people.some(p=>!space.members?.some(m=>m.username===p.username&&m.active))?act('ws-existing','user-round-plus','Добавить с диска','flat'):''),
   'Создать ссылку',async d=>{
    const result=await api('invite',{workspaceId:target,label:d.label.trim(),days:+d.days,limit:+d.limit})
    if(id!==target||!me?.owner)return
    tab='invites'
    present(location.origin+'/space/#join='+result.token,true)
    await render()
   })
  const limit=$('dialog [name=limit]'),estimate=$('#ws-estimate')
  limit.oninput=()=>{
   const n=limit.valueAsNumber,quota=space.personalGiB
   estimate.textContent=limit.validity.valid?'Лимит на человека — '+quota+' ГиБ. На '+n+' '+(n%10===1&&n%100!==11?'место':n%10>1&&n%10<5&&(n%100<12||n%100>14)?'места':'мест')+' — до '+(n*quota).toLocaleString('ru')+' ГиБ.':'Укажите от 1 до 1000 мест.'
  }
  limit.oninput()
 }
 async function membership(username,active){
  await api('workspace-member',{workspaceId:id,username,active})
  dlg.close()
  me=await api('profile')
  tab='members'
  await render()
  toast(active?'Доступ открыт · '+username:'Доступ закрыт · '+username)
 }
 function add(){
  const existing=people.filter(p=>!space.members?.some(m=>m.username===p.username&&m.active))
  if(!existing.length)return
  modal('Добавить с диска','<label>Участник<select name="username" required>'+existing.map(p=>'<option>'+esc(p.username)+'</option>').join('')+'</select></label>'+
    notice('Участник получит доступ к «Готовому» и своей личной папке в пространстве «'+space.name+'». Если он уже участвовал, вернётся доступ к прежним файлам.'),'Открыть доступ',d=>membership(d.username,true))
 }
 function person(m){
  modal(m.username,m.active?notice('Отключить участника от пространства «'+space.name+'»? Файлы останутся у владельца. Другие папки диска не изменятся.'):
     notice('Вернуть доступ к личным файлам и папке «Готовое» в пространстве «'+space.name+'»?'),m.active?'Отключить от пространства':'Вернуть доступ',()=>membership(m.username,!m.active))
  if(m.active)$('dialog [type=submit]').classList.add('danger')
 }
 function accept(){
  const target=id
  modal('Сбор файлов','<div class="pair">'+number('Лимит, ГиБ','gib',Math.min(5,space.inboxGiB),space.inboxGiB)+duration+'</div>'+
   notice('Гости смогут отправлять файлы по ссылке без регистрации. Файлы появятся во «Входящих» пространства «'+space.name+'». Увидеть или заменить чужие файлы гости не смогут.')+
   notice('Лимит общий для всех отправителей по этой ссылке. Вся папка «Входящие» вмещает до '+space.inboxGiB+' ГиБ.'),'Создать ссылку',async d=>{
    const result=await api('drop-create',{workspaceId:target,days:+d.days,gib:+d.gib})
    if(id!==target||!me?.owner)return
    tab='drops'
    const address=location.origin+result.url
    modal('Ссылка «Сдать файлы»',notice('Действует до '+date(result.expiresAt)+'. Передайте ссылку тем, кто будет загружать файлы.')+'<input readonly aria-label="Ссылка" value="'+esc(address)+'">'+act('clipboard','copy','Скопировать ссылку','primary'))
    $('dialog input').select()
    copy(address).catch(()=>{})
    await render()
   })
 }
 function publishButton(f,i,dialog=false){
  if(!me.owner||f.dir||!['inbox','personal'].includes(here()?.kind))return ''
  return act('ws-publish:'+i,'arrow-up-right','В Готовое',dialog?'flat':'ws-publish')
 }
 function publish(f){
  const origin=here()
  if(!origin||!['inbox','personal'].includes(origin.kind)||f.dir)return
  const destination=group(origin.workspaceId).find(x=>x.kind==='ready')
  if(!destination)throw Error('Обновите список папок и повторите попытку.')
  const source=path+'/'+f.name
  modal('Скопировать в «Готовое»?','<label>Имя файла<input name="name" required maxlength="255" value="'+esc(f.name)+'"></label>'+
    notice('Файл увидят все участники пространства «'+origin.workspaceName+'». Исходник останется на месте. Если имя занято, выберите другое.'),'Скопировать',async d=>{
      const name=d.name.trim()
      if(!name||name==='.'||name==='..'||/[\\/:*?"<>|]/.test(name))throw Error('Укажите допустимое имя файла.')
      if(restoring)throw Error('Дождитесь окончания операции с файлом.')
      const box=$('#working')
      restoring=true
      box.textContent='Копируем '+name
      box.hidden=false
      const submit=$('dialog [type=submit]')
      submit.textContent='Копируем…'
      try{
       await api('workspace-publish',{path:source,to:'/'+destination.name+'/'+name})
       if(submit.isConnected)dlg.close()
       toast('Скопировано в «Готовое» · '+name)
      }finally{restoring=false;box.hidden=true;box.replaceChildren();submit.textContent='Скопировать'}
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
  case 'ws-revoke':return confirmAct('Закрыть приглашение?',invites[n].label+' · Подключённые участники сохранят доступ.','Закрыть приглашение','revoke',{id:invites[n].id})
  case 'ws-drop':return accept()
  case 'ws-copy':return copy(location.origin+drops[n].url)
  case 'ws-dropclose':return confirmAct('Закрыть сбор файлов?','Эта ссылка перестанет принимать новые файлы. Полученные материалы останутся во «Входящих».','Закрыть ссылку','drop-revoke',{id:drops[n].id})
  }
 }
 return {reset,route,link,hint,pills,memberships,trail,folderName,rootCards,load,rows:renderRows,publishButton,action}
})()
