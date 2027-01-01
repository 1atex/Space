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
 const stamp=t=>new Date(t).toLocaleString(SpaceLang.locale,{dateStyle:'short',timeStyle:'short'})
 async function connected(){
  const owner=me,data=await api('group-devices')
  if(me!==owner||!me?.owner)return
  devices=data.items
  const lines=devices.map((v,i)=>'<div class="grp-line">'+icon('monitor')+'<span>'+esc(v.username)+' · '+esc(v.id.slice(0,8))+
   '<small>'+tr('Подключён')+' '+stamp(v.created)+'</small><small>'+(v.lastSeen?'Veldisk '+esc(v.version)+' · '+stamp(v.lastSeen):tr('Нет данных о последней связи'))+'</small></span>'+
   act('grp-revoke:'+i,'x',tr('Отключить устройство'))+'</div>').join('')
  modal(tr('Устройства ·')+' '+devices.length,notice(tr('Здесь показаны ПК, подключённые через браузер. Отзыв остановит новые обращения с выбранного устройства. Скачанные файлы останутся на ПК.'))+
   (devices.length?'<input id="grp-filter" type="search" placeholder="'+tr('Логин или код устройства')+'" aria-label="'+tr('Фильтр устройств')+'"><div class="grp-machines">'+lines+'<p class="muted" hidden>'+tr('Ничего не найдено')+'</p></div>':notice(tr('Пока нет подключённых устройств.'))))
  if(devices.length)$('#grp-filter').oninput=e=>{
   const term=e.target.value.trim().toLowerCase()
   const found=[...dlg.querySelectorAll('.grp-line')].map((line,i)=>{
    const v=devices[i]
    line.hidden=!v.username.includes(term)&&!v.id.startsWith(term)
    return !line.hidden
   })
   $('.grp-machines .muted').hidden=found.some(Boolean)
  }
 }
 function revoke(d){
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
