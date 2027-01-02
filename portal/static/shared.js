'use strict'
// A drive root is a server-side mount. Never expand a nested-folder request
// into an invitation for the whole mount.
const SharedUI=(()=>{
 const connect=(style='primary')=>SpaceLang.desktop?'':act('sh-connect','monitor',tr('Подключить в Windows'),style)
 const num=(title,name,value,max,min=1)=>'<label>'+title+'<input type="number" name="'+name+'" required min="'+min+'" max="'+max+'" value="'+value+'"></label>'
 const choices=(selected='write',remove=false)=>'<label>'+tr('Права')+'<select name="role">'+[['write',tr('Редактор')],['read',tr('Читатель')],...(remove?[['',tr('Отключить')]]:[])].map(([value,label])=>'<option value="'+value+'" '+(selected===value?'selected':'')+'>'+label+'</option>').join('')+'</select></label>'
 const roles=()=>notice(tr('Редактор может добавлять, изменять и удалять файлы. Читатель может смотреть и скачивать.'))
 const button=(cmd,i,label)=>act('sh-'+cmd,i,label,'flat')
 const line=(name,desc,buttons)=>'<div class="sh-line"><div><strong>'+esc(name)+'</strong><small>'+esc(desc)+'</small></div>'+buttons+'</div>'
 const linkLabel=tr('Ссылка для участников')
 const fullPath=f=>'/'+f.name
 const rootAt=p=>me.folders.find(f=>f.name===p.split('/')[1])
 const disabled=()=>modal(tr('Управление недоступно'),notice(tr('Попросите владельца диска или создателя папки изменить доступ.')))
 function shortcut(hash){
  const found=/^(shared-create|shared-manage|shared-invite|shared-access|request-files|folder-link|file-history|browse-file|share-file|send-file)(?:\/(.*))?$/.exec(hash)
  if(!found)return null
  let relative=''
  try{relative=decodeURIComponent(found[2]||'')}catch{}
  return {action:found[1],path:'/'+relative}
 }
 let selected=null,dropList=[]
 async function create(templateId){
  const data=await api('shared')
  if(!data.canCreate){
   const reason=data.budgetGiB?tr('Все выделенные вам гигабайты уже распределены. Попросите владельца увеличить лимит.'):tr('Владелец диска может разрешить вам создавать общие папки в разделе «Участники».')
   return modal(tr('Нужен лимит для папок'),notice(reason))
  }
  modal(tr('Новая общая папка'),'<label>'+tr('Название')+'<input name="name" maxlength="60" placeholder="'+tr('Например, Друзья')+'" required></label>'+
   RootUI.templateField(data.templates,templateId)+
   num(tr('Размер, ГиБ'),'gib',Math.min(10,data.remainingGiB),data.remainingGiB)+
   notice((me.owner?tr('Квота не резервирует место на сервере.'):tr('Доступно для новых папок —')+' '+data.remainingGiB+' '+tr('ГиБ.'))+' '+tr('Папку увидят только вы, владелец диска и приглашённые участники.')),tr('Создать папку'),async d=>{
    const f=await api('shared-create',{name:d.name.trim(),gib:+d.gib,templateId:d.templateId||undefined})
    sharedBudget=null
    me=await api('profile')
    history.replaceState(null,'',SpaceLang.route()+'#files')
    await render()
    const n=me.folders.findIndex(v=>v.id===f.id)
    modal(tr('Папка создана'),notice('«'+f.name+tr('» появится в корне диска Veldisk.'))+act('sh-invite:'+n,'user-plus',tr('Пригласить людей'),'primary')+
     (me.owner?button('access:'+n,'users-round',tr('Управление доступом')):'')+
     '<a class="flat" href="'+folderLink(fullPath(f))+'">'+icon('folder-open')+tr('Открыть папку')+'</a>')
   })
 }
 function permit(m){
  modal(tr('Общие папки ·')+' '+m.username,num(tr('Общий лимит, ГиБ'),'gib',m.sharedGiB||0,10240,0)+notice(tr('Участник сможет создавать папки в пределах этого лимита и управлять доступом к ним. Значение 0 запрещает создавать новые папки. Существующие папки останутся на месте.')),tr('Сохранить лимит'),async d=>{
   await done('shared-permit',{username:m.username,gib:+d.gib})
   toast(tr('Лимит сохранён'))
  })
 }
 function invite(f){
  modal(tr('Пригласить в «')+f.name+'»',choices()+'<div class="pair">'+num(tr('Мест'),'limit',10,1000)+duration+'</div>'+roles(),tr('Скопировать ссылку'),async d=>{
   const result=await api('shared-invite',{folderId:f.id,days:+d.days,limit:+d.limit,role:d.role})
   present(location.origin+'/space/#join='+result.token,true)
  })
 }
 async function managed(f,op){
  const data=await api('shared')
  const target=data.items.find(item=>item.id===f.id)
  if(!target)return disabled()
  if(op==='sh-invite')return invite(f)
  selected=target
  const members=target.members.map((m,i)=>{
   const creator=target.manager===m.username
   return line(m.username,(creator?tr('Создатель ·')+' ':'')+role(m.role),me.username===m.username?'':act('sh-member:'+i,'settings',tr('Изменить права для')+' '+m.username))
  }).join('')
  const links=target.invites.map((v,i)=>line(role(v.grants[f.id]),(v.expiresAt<=Date.now()?tr('Истекло'):v.used===v.limit?tr('Мест нет'):tr('До')+' '+date(v.expiresAt))+' · '+v.used+' '+tr('из')+' '+v.limit,act('sh-revoke:'+i,'link-2-off',tr('Закрыть приглашение')))).join('')
  modal(tr('Доступ ·')+' '+f.name,act('sh-invite:'+me.folders.indexOf(f),'user-plus',tr('Пригласить людей'),'primary')+
   (me.owner?button('add-member','user-round-plus',tr('Добавить участника'))+button('groups','users-round',tr('Группы')):'')+
   '<h3>'+tr('Участники')+'</h3>'+(members||notice(tr('Пока только владелец диска.')))+
   (links?'<h3>'+tr('Приглашения в эту папку')+'</h3>'+links:'')+
   (me.owner?notice(tr('Приглашения сразу в несколько папок доступны в разделе «Участники».')):''))
 }
 function changeMember(n){
  const target=selected,m=target.members[n],f=me.folders.find(v=>v.id===target.id)
  modal(m.username+' · '+f.name,choices(m.role,true)+roles()+notice(tr('Отключение закроет доступ только к этой папке. Если других папок нет, вход на диск станет недоступен.'))+
   (target.manager===m.username?notice(tr('При ограничении доступа создатель перестанет управлять папкой. Его приглашения в неё закроются.')):''),
   tr('Сохранить'),async d=>{
    await api('shared-member',{folderId:f.id,username:m.username,role:d.role})
    await managed(f)
   })
 }
 function revoke(n){
  const target=selected,f=me.folders.find(v=>v.id===target.id)
  modal(tr('Закрыть приглашение?'),notice(tr('Уже подключённые участники сохранят доступ.')),tr('Закрыть приглашение'),async()=>{
   await api('shared-revoke',{folderId:f.id,id:target.invites[n].id})
   await managed(f)
  })
 }
 async function menu(f,n){
  const target=f.role==='write'&&(await api('shared')).items.find(item=>item.id===f.id)
  const canManage=!!target
  if(me?.folders[n]!==f)return
  const controls=canManage?button('invite:'+n,'user-plus',tr('Пригласить людей'))+button('access:'+n,'users-round',tr('Управление доступом')):notice(role(f.role)+' '+tr('· Управлять доступом может создатель папки или владелец диска.'))
  RootUI.menu(f,n,controls+(f.role==='write'?DeliveryUI.button('root:'+n):'')+button('link:'+n,'link-2',linkLabel)+(me.owner?act('sharefolder:'+n,'link-2',tr('Публичная ссылка'),'flat')+button('drop:'+n,'inbox',tr('Запросить файлы')):''),target)
 }
 function folderLinkDialog(f,p){
  const internal=location.origin+'/space/'+folderLink(p)
  if(!me.owner)return present(internal,false,true)
  modal(tr('Ссылка на папку'),notice(p)+'<label>'+tr('Доступ')+'<select name="audience"><option value="members">'+tr('Участники с доступом к папке')+'</option><option value="anyone">'+tr('Все, у кого есть ссылка')+'</option></select></label>'+
   '<div id="sh-public" hidden>'+duration+'<label>'+tr('Пароль')+'<input type="password" name="password" placeholder="'+tr('Необязательно')+'" autocomplete="new-password"></label>'+notice(tr('Эту папку можно будет скачать без аккаунта.'))+'</div>',tr('Скопировать ссылку'),async d=>{
    if(d.audience==='members')return present(internal,false,true)
    const s=await api('share',{path:p,days:+d.days,password:d.password})
    present(location.origin+s.url,false)
   })
  const select=$('dialog [name=audience]')
  select.onchange=()=>$('#sh-public').hidden=select.value!=='anyone'
 }
 const collectMode=()=>'<label>'+tr('Как разложить файлы')+'<select name="mode"><option value="grouped">'+tr('По папкам отправителей')+'</option><option value="flat">'+tr('В одну папку без имён')+'</option></select></label>'+
  notice(tr('В режиме с папками гости сами указывают имя. Оно не проверяется. При повторном открытии ссылки создаётся новая папка для загрузки.'))
 async function report(link){
  if(!me?.owner||!link?.grouped)return
  const owner=me,data=await api('drop-report',{id:link.id})
  if(owner!==me)return
  const rows=data.items.map(v=>line(v.folder,tr('Файлов')+' '+v.files+' · '+size(v.bytes)+' · '+date(v.at),'')).join('')
  modal(tr('Кто отправил файлы'),notice(tr('Показаны только завершённые загрузки. Имена указаны гостями и не проверены.'))+
   (rows||notice(tr('Пока никто не отправил файлы.'))))
 }
 async function request(f,p){
  if(!me.owner)return modal(tr('Нужны права владельца'),notice(tr('Сбор файлов без регистрации может открыть владелец диска.')))
  const target=f.workspaceId?{workspaceId:f.workspaceId}:{folderId:f.id,path:p}
  const dest=f.workspaceId?me.folders.find(m=>m.workspaceId===f.workspaceId&&m.kind==='inbox'):f
  const max=Math.floor(dest.quotaBytes/1073741824)
  const data=await api('drops')
  dropList=(data.items||[]).filter(v=>f.workspaceId?v.workspaceId===f.workspaceId:v.folderId===f.id&&(v.path||fullPath(f))===p)
  const entries=dropList.map((v,i)=>line(tr('До')+' '+date(v.expiresAt),size(v.usedBytes)+' / '+size(v.quotaBytes)+' '+tr('· Файлов')+'\u00a0'+v.files,
   (v.grouped?act('sh-dropreport:'+i,'users-round',tr('Кто отправил файлы')):'')+act('sh-copydrop:'+i,'copy',tr('Скопировать ссылку'))+act('sh-revokedrop:'+i,'link-2-off',tr('Закрыть сбор')))).join('')
  modal(tr('Запросить файлы'),notice(f.workspaceId?tr('Гости отправят файлы во «Входящие» пространства «')+f.workspaceName+tr('». Видеть их будете только вы.'):tr('Файлы появятся в «')+p+tr('». Их увидят все, кому доступна эта папка.'))+
   '<div class="pair">'+num(tr('Лимит, ГиБ'),'gib',Math.min(max,5),max)+duration+'</div>'+collectMode()+
   notice(tr('Гости смогут только отправить файлы по ссылке. Вход не требуется.'))+(entries?'<h3>'+tr('Действующие ссылки')+'</h3>'+entries:''),
   tr('Скопировать ссылку'),async d=>{
    const v=await api('drop-create',{...target,gib:+d.gib,days:+d.days,grouped:d.mode==='grouped'})
    present(location.origin+v.url,false,false,tr('Гости смогут отправлять файлы до')+' '+date(v.expiresAt)+'.')
   })
 }
 function dispatch({action:command,path:p}){
  if(command==='shared-create')return create()
  if(command==='shared-manage'&&p==='/')return
  if(command==='file-history')return modal(tr('История изменений'),notice(tr('Выбрать версию и восстановить файл может владелец диска.')))
  const f=rootAt(p)
  if(!f||p.split('/').slice(1).some(part=>!part||part==='..'||part==='.'||part.includes('\\')))return disabled()
  if(command==='folder-link')return folderLinkDialog(f,p)
  if(command==='request-files')return request(f,p)
  if(command==='shared-manage'&&!f.workspaceId)return menu(f,me.folders.indexOf(f))
  if(p!==fullPath(f)){
   return modal(tr('Отдельный доступ к папке'),notice(tr('Приглашение даёт доступ ко всей общей папке. Чтобы не открывать соседние файлы, создайте отдельную общую папку и скопируйте туда материалы.'))+act('sh-create','folder-plus',tr('Создать общую папку'),'primary'))
  }
  if(f.workspaceId){
   return modal(f.workspaceName,notice(tr('Участники получают доступ к пространству целиком. В нём каждому создаётся своя папка.'))+'<a class="flat" href="'+SpaceUI.link(f.workspaceId)+'">'+icon('layout-grid')+tr('Открыть пространство')+'</a>')
  }
  return managed(f,command==='shared-invite'?'sh-invite':'sh-access')
 }
 function action(op,n){
  const f=me.folders[n]
  switch(op){
  case 'sh-connect':return window.connectWindows()
  case 'sh-create':return create()
  case 'sh-permit':return permit(info.members[n])
  case 'sh-menu':return menu(f,n)
  case 'sh-invite':case 'sh-access':return managed(f,op)
  case 'sh-member':return changeMember(n)
  case 'sh-groups':case 'sh-add-member':{
   const folder=me.folders.find(v=>v.id===selected.id)
   if(op==='sh-groups')return RootUI.groups(selected,choices,()=>managed(folder))
   return RootUI.addMember(selected,choices,roles,()=>managed(folder))
  }
  case 'sh-revoke':return revoke(n)
  case 'sh-link':return present(location.origin+'/space/'+folderLink(fullPath(f)),false,true)
  case 'sh-linkitem':return folderLinkDialog(rootAt(path),path+'/'+items[n].name)
  case 'sh-drop':return request(f,fullPath(f))
  case 'sh-dropitem':return request(rootAt(path),path+'/'+items[n].name)
  case 'sh-dropreport':return report(dropList[n])
  case 'sh-copydrop':return copy(location.origin+dropList[n].url)
  case 'sh-revokedrop':return confirmAct(tr('Закрыть сбор файлов?'),tr('Полученные материалы останутся на диске.'),tr('Закрыть ссылку'),'drop-revoke',{id:dropList[n].id})
  default:return RootUI.action(op,n)
  }
 }
 return {action,connect,shortcut,dispatch,create,collectMode,report}
})()
