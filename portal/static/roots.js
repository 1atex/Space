'use strict'
const RootUI=(()=>{
 const key=f=>'space.hidden.'+encodeURIComponent(me.username)+'/'+encodeURIComponent(f.id)
 function hidden(f){
  try{return localStorage.getItem(key(f))==='1'}catch{return false}
 }
 const hiddenFolders=()=>me.folders.filter(f=>!f.workspaceId&&hidden(f))
 const command=(name,i,text,style='flat')=>act('sh-'+name,i,text,style)
 const input=(title,value='')=>'<label>'+esc(title)+'<input autocomplete="off" name="name" maxlength="60" required value="'+esc(value)+'"></label>'
 const listRow=(title,desc,buttons)=>'<div class="sh-line"><div><strong>'+esc(title)+'</strong><small>'+esc(desc)+'</small></div>'+buttons+'</div>'
 const metric=(label,value)=>'<div><dt>'+esc(label)+'</dt><dd>'+esc(value)+'</dd></div>'
 const metrics=content=>'<dl class="root-metrics">'+content+'</dl>'
 const bytes=n=>n>=0?size(n):tr('Нет данных')
 const actions=content=>'<div class="root-actions">'+content+'</div>'
 const note=text=>'<div class="root-note">'+icon('info')+'<span>'+esc(text)+'</span></div>'
 const danger=()=>$('dialog [type=submit]').classList.add('danger')
 function tools(){
  const count=hiddenFolders().length
  const body=(me.owner?
   command('preview','eye',tr('Проверить доступ'))+
   command('autoswarm','share-2','AutoSwarm')+
   command('templates','layout-grid',tr('Шаблоны'))+
   command('archived','inbox',tr('Архив')):'')+
   (count?command('hidden','eye-off',tr('Скрытые')+' · '+count):'')+Explorer.shortcuts()
  return body?'<div class="root-tools">'+body+'</div>':''
 }
 function menu(f,n,controls,target){
  const summary=metrics(metric(tr('Занято'),bytes(f.usedBytes))+
   metric(tr('Лимит'),bytes(f.quotaBytes))+
   metric(tr('Ваш доступ'),me.owner?tr('Владелец'):role(f.role)))
  const manage=me.owner?
   command('autoswarm:'+n,'share-2','AutoSwarm')+
   command('rename:'+n,'pencil',tr('Переименовать'))+
   command('quota:'+n,'hard-drive',tr('Изменить лимит'))+
   command('save-template:'+n,'layout-grid',tr('Сохранить как шаблон')):''
  const personal=hidden(f)?command('show:'+n,'eye',tr('Показать на диске')):command('hide:'+n,'eye-off',tr('Скрыть у меня'))
  const end=me.owner?command('archive:'+n,'inbox',tr('В архив')):
   me.folders.length>1?command('leave:'+n,'log-out',tr('Выйти из папки'),'flat red'):notice(SpaceLang.desktop?tr('Выйти из последней папки нельзя. Её можно скрыть в приложении.'):tr('Выйти из последней папки нельзя. Её можно скрыть в этом браузере.'))
  const creator=target?notice(tr('Создатель')+' · '+(target.manager||tr('Владелец'))):''
  modal(f.name,summary+creator+actions(controls)+actions(manage+personal+end))
 }
 async function refresh(text){
  sharedBudget=null
  dlg.close()
  me=await api('profile')
  if(path&&!me.folders.some(f=>f.name===path.split('/')[1]))history.replaceState(null,'',SpaceLang.route()+'#files')
  await render()
  toast(text)
 }
 async function save(op,data,text){
  await api('shared-'+op,data)
  await refresh(text)
 }
 function visibility(f,hide){
  try{
   if(hide)localStorage.setItem(key(f),'1')
   else localStorage.removeItem(key(f))
  }catch{throw Error(SpaceLang.desktop?tr('Не удалось сохранить настройки Veldisk.'):tr('Разрешите браузеру сохранять настройки.'))}
  dlg.close()
  if(hide)toast(SpaceLang.desktop?tr('Папка скрыта только в приложении. Доступ сохранён.'):tr('Папка скрыта только в этом браузере. Доступ сохранён.'))
  return render()
 }
 function hiddenList(){
  const list=hiddenFolders().map(f=>listRow(f.name,role(f.role),
   act('sh-show:'+me.folders.indexOf(f),'eye',tr('Показать на диске')+' · '+f.name)))
  modal(tr('Скрытые папки'),notice(SpaceLang.desktop?tr('Эти папки скрыты в приложении. В Проводнике они остаются видны.'):tr('Здесь собраны папки, скрытые на главной странице в этом браузере. В Проводнике они остаются видны.'))+list.join(''))
 }
 function leave(f){
  modal(tr('Выйти из папки?'),notice(f.name)+note(tr('Вы потеряете личный доступ к папке. Для повторного входа потребуется приглашение.'))+
   notice(tr('Если вы получаете доступ через группу, обратитесь к владельцу диска.')),
   tr('Выйти из папки'),()=>save('leave',{folderId:f.id},tr('Вы вышли из папки')))
  danger()
 }
 function edit(f,rename){
  const gib=Math.round(f.quotaBytes/1073741824)
  const title=rename?tr('Переименовать'):tr('Изменить лимит')
  const form=rename?input(tr('Новое название'),f.name)+
   note(tr('Старое имя останется зарезервированным. Ссылки закроются, путь изменится у всех участников. Завершите передачи и закройте открытые файлы.')):
   '<label>'+tr('Лимит, ГиБ')+'<input type="number" min="1" max="10240" name="gib" value="'+gib+'" required></label>'+
   notice(tr('Занято')+' · '+bytes(f.usedBytes))+note(tr('Лимит должен покрывать занятое место. Он не резервирует пространство на сервере.'))
  modal(title+' · '+f.name,form,tr('Сохранить'),d=>save('edit',{
   folderId:f.id,name:rename?d.name.trim():f.name,gib:rename?gib:+d.gib,expectedName:f.name,expectedGiB:gib
  },rename?tr('Папка переименована'):tr('Лимит сохранён')))
  if(rename)$('dialog input').select()
 }
 function saveTemplate(f){
  modal(tr('Сохранить как шаблон'),input(tr('Название шаблона'),f.name)+note(tr('В шаблон войдёт только структура подпапок. Файлы, права и ссылки останутся в исходной папке.')),
   tr('Сохранить'),async d=>{
    await api('shared-template',{folderId:f.id,name:d.name.trim()})
    await templates()
   })
  $('dialog input').select()
 }
 function templateField(templates,selected){
  if(!templates?.length)return ''
  return '<label>'+tr('Шаблон')+'<select name="templateId"><option value="">'+tr('Пустая папка')+'</option>'+
   templates.map(t=>'<option value="'+esc(t.id)+'"'+(selected===t.id?' selected':'')+'>'+esc(t.name)+' · '+esc(t.count)+'</option>').join('')+'</select></label>'
 }
 async function templates(){
  const data=await api('shared')
  const items=data.templates||[]
  const content=items.map((t,i)=>listRow(t.name,tr('Подпапок')+' · '+t.count,
   act('sh-use-template:'+i,'folder-plus',tr('Создать папку')+' · '+t.name)+
   act('sh-remove-template:'+i,'trash-2',tr('Удалить шаблон')+' · '+t.name)))
  modal(tr('Шаблоны'),notice(tr('Откройте меню любой общей папки и выберите «Сохранить как шаблон».'))+
   (content.join('')||note(tr('Сохранённых шаблонов пока нет.'))))
  for(const [i,t] of items.entries()){
   bindRow('use-template',i,()=>SharedUI.create(t.id))
   bindRow('remove-template',i,()=>modal(tr('Удалить шаблон?'),notice(t.name)+note(tr('Созданные папки и файлы останутся на месте.')),tr('Удалить шаблон'),async()=>{
    await api('shared-template-delete',{id:t.id})
    await templates()
   }))
  }
 }
 function bindRow(name,i,fn){
  const el=dlg.querySelector('[data-do="sh-'+name+':'+i+'"]')
  el.onclick=async e=>{
   e.stopPropagation()
   el.disabled=true
   try{await fn()}catch(err){showError(err)}finally{el.disabled=false}
  }
 }

 async function archive(f){
  const owner=me
  const [detail,data]=await Promise.all([api('shared-inspect',{folderId:f.id}),api('shared')])
  if(owner!==me)return
  const target=data.items.find(t=>t.id===f.id)
  if(!target||target.name!==f.name)throw Error(tr('Список папок изменился. Обновите страницу.'))
  const people=target.members.map(m=>m.username).join(', ')
  const impact=metrics(metric(tr('Занято'),bytes(detail.usedBytes))+metric(tr('Участники'),detail.members)+
   metric(tr('Ссылки'),detail.links)+metric(tr('Приглашения'),detail.invites)+metric(tr('Активные записи'),detail.activeWrites))
  const message=tr('Участники потеряют доступ. Ссылки и приглашения закроются. Данные останутся в архиве на 30 дней и продолжат занимать место. Восстановить папку можно под новым именем.')
  const body=impact+(people?notice(tr('Участники')+' · '+people):'')+(detail.lastFolder?.length?note(detail.lastFolder.join(', ')+' · '+tr('Участники потеряют доступ ко всему диску. Это их последняя папка.')):'')+note(message)
  const title=tr('В архив')+' · '+f.name
  if(detail.activeWrites>0)return modal(title,body+notice(tr('Дождитесь завершения записи и повторите попытку.')))
  modal(title,body,tr('Переместить в архив'),()=>save('archive',{folderId:f.id,name:f.name},tr('Папка в архиве')))
 }
 function restore(f){
  modal(tr('Восстановить папку')+' · '+f.name,input(tr('Новое название'))+
   note(tr('Прежнее имя зарезервировано. Папку увидит только владелец диска. Пригласите участников заново.')),
   tr('Восстановить папку'),d=>save('restore',{folderId:f.id,name:d.name.trim()},tr('Папка восстановлена')))
 }
 function purge(f){
  modal(tr('Удалить навсегда?'),note(tr('Все данные этой папки будут удалены без возможности восстановления.'))+
   notice(f.name+' · '+bytes(f.usedBytes))+input(tr('Введите название папки для подтверждения')),tr('Удалить навсегда'),async d=>{
    if(d.name!==f.name)throw Error(tr('Название не совпадает.'))
    await api('shared-purge',{folderId:f.id,name:d.name})
    await archived()
   })
  danger()
 }
 async function archived(){
  const data=await api('shared')
  const items=data.archive||[]
  for(const f of items)if(f.expires*1000<=Date.now())f.purging=true
  const content=items.map((f,i)=>listRow(f.name,bytes(f.usedBytes)+' · '+(f.purging?tr('Идёт удаление'):tr('Удаление')+' '+date(f.expires*1000)),
   f.purging?'':act('sh-restore:'+i,'refresh-cw',tr('Восстановить папку')+' · '+f.name)+
   act('sh-purge:'+i,'trash-2',tr('Удалить навсегда')+' · '+f.name)))
  modal(tr('Архив'),notice(tr('Папки хранятся 30 дней. До удаления они занимают место на сервере.'))+
   (content.join('')||note(tr('В архиве пока нет папок.'))))
  for(const [i,f] of items.entries()){
   if(f.purging)continue
   bindRow('restore',i,()=>restore(f))
   bindRow('purge',i,()=>purge(f))
  }
 }
 const selectMember=people=>'<label>'+tr('Участник')+'<select name="username">'+people.map(m=>'<option>'+esc(m.username)+'</option>').join('')+'</select></label>'
 async function preview(){
  const owner=me
  const data=await api('people')
  if(me!==owner||!me?.owner)return
  const people=data.members.filter(m=>!m.owner&&m.username!==owner.username)
  if(!people.length)return modal(tr('Проверить доступ'),notice(tr('Пока только владелец диска.')))
  modal(tr('Проверить доступ'),selectMember(people)+notice(tr('Общие папки, доступные участнику лично или через группы.'))+
   '<div id="root-preview" aria-live="polite"></div>')
  const select=$('dialog [name=username]'),view=$('#root-preview')
  select.onchange=async()=>{
   const username=select.value
   view.textContent=tr('Загрузка…')
   try{
    const result=await api('shared-preview',{username})
    if(!view.isConnected||select.value!==username)return
    view.innerHTML=(result.items||[]).map(f=>{
     const lines=[]
     if(f.direct)lines.push(tr('Личные права')+' · '+role(f.direct))
     if(f.groups?.length)lines.push(tr('Через группы')+' · '+f.groups.join(', '))
     return listRow(f.name,lines.join(' / '),'<span class="pill">'+esc(role(f.role))+'</span>')
    }).join('')||note(tr('Нет доступа к общим папкам.'))
   }catch(e){if(select.value===username)view.textContent=e.message}
  }
  await select.onchange()
 }
 async function addMember(target,choices,roles,callback){
  const data=await api('people')
  const people=data.members.filter(m=>!m.owner&&m.username!==me.username&&!target.members.some(other=>other.username===m.username))
  if(!people.length)return modal(tr('Добавить участника'),notice(tr('Все зарегистрированные участники уже имеют доступ или на диске пока никого нет.'))+
   command('invite:'+me.folders.findIndex(v=>v.id===target.id),'user-plus',tr('Пригласить людей'),'primary'))
  modal(tr('Добавить участника')+' · '+target.name,selectMember(people)+choices('read')+roles(),tr('Добавить участника'),async d=>{
   await api('shared-member',{folderId:target.id,username:d.username,role:d.role})
   await callback()
  })
 }
 async function groups(target,choices,callback){
  const owner=me,data=await api('groups')
  if(me!==owner||!me?.owner)return
  const items=data.items||[]
  const content=items.map((g,i)=>listRow(g.name,(g.grants[target.id]?role(g.grants[target.id]):tr('Нет доступа'))+' · '+
   tr('Участники ·')+' '+g.members.length,act('sh-group:'+i,'settings',tr('Настроить группу')+' · '+g.name)))
  modal(tr('Группы')+' · '+target.name,notice(tr('Назначайте доступ сразу нескольким людям. Каждый сохранит и свои личные права.'))+
   content.join('')+'<a class="flat" href="#people">'+icon('users-round')+tr('Участники')+' · '+tr('Группы')+'</a>')
  for(const [i,g] of items.entries())bindRow('group',i,()=>{
   const current=g.grants[target.id]
   modal(g.name+' · '+target.name,choices(current||'read',!!current)+
    notice(tr('Участники ·')+' '+g.members.length+(g.members.length?' · '+g.members.join(', '):''))+
    note(tr('Изменения вступят в силу для всех участников группы. Если у человека не останется ни одной папки, доступ к диску закроется.')),
    tr('Сохранить'),async d=>{
     const grants={...g.grants,[target.id]:d.role}
     if(!d.role)delete grants[target.id]
     if(!Object.keys(grants).length)throw Error(tr('Выберите хотя бы одну папку.'))
     await api('group-save',{name:g.name,id:g.id,rev:g.rev,members:g.members,grants})
     await callback()
    })
  })
 }
 function action(op,n){
  const f=me.folders[n]
  switch(op){
  case 'sh-hide':return visibility(f,true)
  case 'sh-hidden':return hiddenList()
  case 'sh-show':return visibility(f,false)
  case 'sh-leave':return leave(f)
  case 'sh-rename':return edit(f,true)
  case 'sh-quota':return edit(f,false)
  case 'sh-save-template':return saveTemplate(f)
  case 'sh-templates':return templates()
  case 'sh-preview':return preview()
  case 'sh-autoswarm':return AutoSwarmUI(f?.id)
  case 'sh-archive':return archive(f)
  case 'sh-archived':return archived()
  }
 }
 return {action,tools,menu,hidden,templateField,addMember,groups}
})()
