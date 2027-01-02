'use strict'
window.GroupsUI=(()=>{
 let groups=[],devices=[]
 const buttons=()=>act('grp-list','users-round',tr('Группы'),'outline')+act('grp-devices','monitor',tr('Устройства'),'outline')
 function personal(m){
  if(!m.groups?.length)return grants(Object.fromEntries(m.folders.map(f=>[f.id,f.role])))
  const via=me.folders.filter(f=>m.inherited?.[f.id]).map(f=>esc(f.name)+' · '+role(m.inherited[f.id]))
  return '<h3>'+tr('Через группы')+'</h3>'+notice(m.groups.join(', '))+
   '<div class="grp-inherited">'+via.map(x=>'<div>'+x+'</div>').join('')+'</div>'+
   notice(tr('Ниже — личные права. Действует более высокий уровень. Чтобы убрать групповой доступ, измените состав группы.'))+
   grants(m.personal||{},tr('Личные права'),tr('Не выдано'))
 }
 const ord=(a,b)=>a.localeCompare(b,SpaceLang.locale,{numeric:true})
 async function list(){
  const owner=me,data=await api('groups')
  if(me!==owner||!me?.owner)return
  groups=data.items.sort((a,b)=>ord(a.name,b.name))
  const lines=groups.map((g,i)=>'<button type="button" class="grp-line" data-do="grp-edit:'+i+'">'+icon('users-round')+
   '<span>'+esc(g.name)+'<small>'+tr('Участники ·')+' '+g.members.length+'　'+tr('Папки ·')+' '+Object.keys(g.grants).length+'</small></span>'+icon('pencil')+'</button>').join('')
  modal(tr('Группы'),notice(tr('Назначайте доступ сразу нескольким людям. Каждый сохранит и свои личные права.'))+lines+act('grp-new','plus',tr('Создать группу'),'primary grp-create'))
 }
 function edit(g){
  const people=info.members.filter(m=>!m.owner).map(m=>m.username)
  if(g?.members.some(n=>!people.includes(n)))throw Error(tr('Список участников изменился. Обновите страницу.'))
  if(g&&Object.keys(g.grants).some(k=>!me.folders.some(f=>f.id===k)))throw Error(tr('Список папок изменился. Обновите страницу.'))
  const selected=new Set(g?.members)
  const peopleList=people.map((u,i)=>'<label class="grp-member"><input type="checkbox" name="user'+i+'"'+(selected.has(u)?' checked':'')+'><span>'+esc(u)+'</span></label>').join('')
  modal(g?tr('Настроить группу'):tr('Создать группу'),
   '<label>'+tr('Название')+'<input name="name" maxlength="60" required value="'+esc(g?.name)+'" placeholder="'+tr('Например, Монтаж')+'"></label>'+
   '<h3>'+tr('Участники')+' <span id="grp-count"></span></h3>'+
   (people.length?'<input id="grp-find" type="search" aria-label="'+tr('Поиск по логину')+'" placeholder="'+tr('Найти по логину')+'">'+
   '<div class="grp-actions"><button type="button" id="grp-all">'+tr('Выбрать видимых')+'</button><button type="button" id="grp-none">'+tr('Снять выбор')+'</button></div>'+
   '<div class="grp-checks">'+peopleList+'<small hidden>'+tr('Никого не нашли')+'</small></div>':notice(tr('Пригласите участников на диск, затем добавьте их в группу.')))+
   grants(g?.grants||{})+notice(tr('Изменения вступят в силу для всех участников группы. Если у человека не останется ни одной папки, доступ к диску закроется.'))+
   (g?act('grp-delete:'+groups.indexOf(g),'x',tr('Удалить группу'),'flat red'):''),
   g?tr('Сохранить изменения'):tr('Создать группу'),async d=>{
    const members=people.filter((u,i)=>d['user'+i]),rights=choices(d)
    if(!Object.keys(rights).length)throw Error(tr('Выберите хотя бы одну папку.'))
    if(members.length>200)throw Error(tr('В группе может быть до 200 участников.'))
    const args={name:d.name.trim(),members,grants:rights}
    if(g)Object.assign(args,{id:g.id,rev:g.rev})
    await done('group-save',args)
    toast(g?tr('Доступ группы обновлён'):tr('Группа создана'))
   })
  if(!people.length)return
  const boxes=[...dlg.querySelectorAll('.grp-member input')]
  const count=()=>$('#grp-count').textContent='· '+boxes.filter(b=>b.checked).length+' '+tr('из')+' '+boxes.length
  const visible=()=>boxes.filter(b=>!b.parentElement.hidden)
  $('#grp-find').oninput=e=>{
   const term=e.target.value.trim().toLowerCase()
   boxes.forEach((b,i)=>b.parentElement.hidden=!people[i].includes(term))
   $('.grp-checks small').hidden=visible().length>0
  }
  $('#grp-find').onkeydown=e=>{if(e.key==='Enter')e.preventDefault()}
  $('#grp-all').onclick=()=>{visible().forEach(b=>b.checked=true);count()}
  $('#grp-none').onclick=()=>{visible().forEach(b=>b.checked=false);count()}
  $('.grp-checks').onchange=count
  count()
 }
 function remove(g){
  confirmAct(tr('Удалить группу «')+g.name+'»?',tr('Права, выданные через эту группу, будут сняты. Личные права, другие группы и файлы сохранятся. Если у человека не останется папок, он потеряет доступ к диску.'),tr('Удалить группу'),'group-delete',{id:g.id,rev:g.rev})
 }
 const stamp=t=>seenAt.format(new Date(t))
 function category(v){
  if(v.grantOnly)return 'grant'
  if(staleClient(v))return 'stale'
  if(needsHelp(v))return 'attention'
  if(needsUpdate(v)||v.updateState&&!['manual','idle'].includes(v.updateState))return 'waiting'
  if(compareVersion(clientTarget(v),v.version)===0)return 'current'
  return 'unknown'
 }
 function guidance(v){
  if(v.grantOnly)return tr('По этому разрешению нет отчёта об установке.')
  if(staleClient(v))return tr('Откройте Veldisk на ПК и проверьте соединение.')
  if(v.updateState==='failed')return tr('На ПК откройте меню Veldisk и выберите «Проверить обновления».')
  if(pendingDrive(v))return tr('Проверьте установку WinFsp. Убедитесь, что буква диска свободна.')
  const actions={files:tr('Закройте открытые файлы и окно приложения.'),transfer:tr('Дождитесь окончания передачи.'),manual:tr('Скачайте новую версию у своего издателя.'),wave:tr('Обновление появится после открытия следующей волны.')}
  return Object.hasOwn(actions,v.updateState)?actions[v.updateState]:''
 }
 function machine(v,i,labels){
  const kind=category(v),next=v.nextCheck>Date.now()&&!staleClient(v)
  const channels={official:tr('Официальный'),custom:tr('Свой издатель'),manual:tr('Вручную')}
  const channel=Object.hasOwn(channels,v.channel)?channels[v.channel]:tr('Неизвестно')
  const target=clientTarget(v),code=v.id?v.id.slice(0,8):v.code
  const mount=v.mountedAt?tr('Диск подключался')+' · '+stamp(v.mountedAt):pendingDrive(v)?tr('Подключение диска не подтверждено'):''
  const state=v.grantOnly?'':updateLabel(v)||(pendingDrive(v)?mount:'')
  const facts=[v.version?'Veldisk '+v.version:'',v.grantOnly?'':tr('Канал')+' · '+channel,
   v.grantOnly||v.channel==='manual'?'':tr('Версия издателя')+' · '+(target||tr('Неизвестно'))]
  const last=v.lastSeen?tr('Последнее подключение')+' · '+stamp(v.lastSeen):tr('Нет данных о последней связи')
  const detail=[last,mount===state?'':mount,next?tr('Проверка обновлений')+' · '+stamp(v.nextCheck):'']
  return '<article class="fleet-row" data-kind="'+kind+'">'+icon('monitor')+
   '<div><div class="fleet-title"><strong>'+esc(v.username)+'</strong><code>'+esc(code)+'</code><span>'+esc(state||labels[kind])+'</span></div>'+
   [facts,detail].map(row=>'<div class="fleet-facts">'+row.filter(Boolean).map(f=>'<span>'+esc(f)+'</span>').join('')+'</div>').join('')+
   (guidance(v)?'<div class="fleet-hint">'+esc(guidance(v))+'</div>':'')+
   (v.id?act('grp-revoke:'+i,'x',tr('Отключить устройство'),'fleet-revoke'):'')+'</div></article>'
 }
 async function connected(){
  const owner=me,data=await api('group-devices')
  if(me!==owner||!me?.owner||mode!=='people')return
  const reports=data.reports||[],linked=new Set(reports.map(c=>c.id).filter(Boolean))
  const grants=data.items.filter(g=>!linked.has(g.id)).map(g=>({...g,grantOnly:true}))
  const labels={attention:tr('Требуют внимания'),waiting:tr('В ожидании'),stale:tr('Давно нет связи'),current:tr('Актуальная версия'),unknown:tr('Версия не определена'),grant:tr('Другие разрешения')}
  const kinds=Object.keys(labels),rank=v=>kinds.indexOf(category(v))
  devices=reports.concat(grants).sort((a,b)=>rank(a)-rank(b)||ord(a.username,b.username)||b.lastSeen-a.lastSeen)
  const count=kind=>devices.filter(v=>category(v)===kind).length
  const filter=(id,name,n)=>'<button type="button" data-kind="'+id+'" aria-pressed="'+(id==='all')+'">'+esc(name)+' <span>'+n+'</span></button>'
  const filters=filter('all',tr('Все'),devices.length)+kinds.filter(count).map(k=>filter(k,labels[k],count(k))).join('')
  const summary=tr('Установки за последние 30 дней')+' · '+reports.length+' / '+tr('Участники')+' · '+new Set(reports.map(v=>v.username)).size
  modal(tr('Устройства'),'<div class="fleet"><div class="fleet-heading">'+esc(summary)+act('grp-devices','refresh-cw',tr('Обновить'))+'</div>'+
   (devices.length?'<input id="grp-filter" type="search" placeholder="'+tr('Логин, версия или код устройства')+'" aria-label="'+tr('Фильтр устройств')+'">'+
    '<div class="fleet-filters">'+filters+'</div><div class="grp-machines"></div>'+
    notice(tr('Отдельно можно отключить только вход через браузер. Отзыв остановит новые обращения. Уже скачанные файлы останутся на ПК.')):
    notice(tr('Пока нет подключённых устройств.')) )+'</div>')
  if(!devices.length)return
  const search=$('#grp-filter'),list=$('.grp-machines')
  let chosen='all'
  function show(){
   const term=search.value.trim().toLowerCase()
   const matches=[]
   devices.forEach((v,i)=>{
    if((chosen==='all'||category(v)===chosen)&&[v.username,v.id?.slice(0,8)||v.code,v.version].some(s=>s?.toLowerCase().includes(term)))matches.push(i)
   })
   list.innerHTML=matches.length?'':notice(tr('Ничего не найдено'))
   list.scrollTop=0
   let offset=0
   function more(){
    const chunk=matches.slice(offset,offset+50)
    offset+=chunk.length
    list.insertAdjacentHTML('beforeend',chunk.map(i=>machine(devices[i],i,labels)).join(''))
    if(offset<matches.length){
     const next=document.createElement('button')
     next.type='button';next.className='flat';next.textContent=tr('Показать ещё')
     next.onclick=()=>{next.remove();more()}
     list.append(next)
    }
   }
   more()
  }
  $('.fleet-filters').onclick=e=>{
   const btn=e.target.closest('button')
   if(!btn)return
   chosen=btn.dataset.kind
   for(const b of btn.parentElement.children)b.setAttribute('aria-pressed',String(b===btn))
   show()
  }
  search.oninput=show
  show()
 }
 function revoke(d){
  if(!d?.id)return
  modal(tr('Отключить устройство?'),notice(d.username+' · '+d.id.slice(0,8)+' '+tr('· подключение')+' '+stamp(d.created))+notice(tr('Для повторного доступа потребуется заново подключить ПК. Другие устройства сохранят доступ.')),tr('Отключить'),async()=>{
   await api('group-revoke',{username:d.username,id:d.id})
   dlg.close()
   await connected()
   toast(tr('Устройство отключено'))
  })
  $('dialog [type=submit]').classList.add('danger')
 }
 function action(op,n){
  if(!me?.owner)return
  switch(op){
  case 'grp-list':return list()
  case 'grp-new':return edit()
  case 'grp-edit':return edit(groups[n])
  case 'grp-delete':return remove(groups[n])
  case 'grp-devices':return connected()
  case 'grp-revoke':return revoke(devices[n])
  }
 }
 return {buttons,personal,action}
})()
