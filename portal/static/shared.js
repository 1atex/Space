'use strict'
// A drive root is a server-side mount. Never expand a nested-folder request
// into an invitation for the whole mount.
const SharedUI=(()=>{
 const connect=(style='primary')=>act('sh-connect','monitor','Подключить в Windows',style)
 const num=(title,name,value,max,min=1)=>'<label>'+title+'<input type="number" name="'+name+'" required min="'+min+'" max="'+max+'" value="'+value+'"></label>'
 const choices=(selected='write',remove=false)=>'<label>Права<select name="role">'+[['write','Редактор'],['read','Читатель'],...(remove?[['','Отключить']]:[])].map(([value,label])=>'<option value="'+value+'" '+(selected===value?'selected':'')+'>'+label+'</option>').join('')+'</select></label>'
 const roles=()=>notice('Редактор может добавлять, изменять и удалять файлы. Читатель может смотреть и скачивать.')
 const button=(cmd,i,label)=>act('sh-'+cmd,i,label,'flat')
 const line=(name,desc,buttons)=>'<div class="sh-line"><div><strong>'+esc(name)+'</strong><small>'+esc(desc)+'</small></div>'+buttons+'</div>'
 const linkLabel='Ссылка для участников'
 const fullPath=f=>'/'+f.name
 const rootAt=p=>me.folders.find(f=>f.name===p.split('/')[1])
 const disabled=()=>modal('Управление недоступно',notice('Попросите владельца диска или создателя папки изменить доступ.'))
 function shortcut(hash){
  const found=/^(shared-create|shared-invite|shared-access|request-files|folder-link|file-history|browse-file|share-file)(?:\/(.*))?$/.exec(hash)
  if(!found)return null
  let relative=''
  try{relative=decodeURIComponent(found[2]||'')}catch{}
  return {action:found[1],path:'/'+relative}
 }
 let selected=null,dropList=[]
 async function create(){
  const data=await api('shared')
  if(!data.canCreate){
   const reason=data.budgetGiB?'Все выделенные вам гигабайты уже распределены. Попросите владельца увеличить лимит.':'Владелец диска может разрешить вам создавать общие папки в разделе «Участники».'
   return modal('Нужен лимит для папок',notice(reason))
  }
  modal('Новая общая папка','<label>Название<input name="name" maxlength="60" placeholder="Например, Друзья" required></label>'+
   num('Размер, ГиБ','gib',Math.min(10,data.remainingGiB),data.remainingGiB)+
   notice((me.owner?'Квота не резервирует место на сервере.':'Доступно для новых папок — '+data.remainingGiB+' ГиБ.')+' Папку увидят только вы, владелец диска и приглашённые участники.'),'Создать папку',async d=>{
    const f=await api('shared-create',{name:d.name,gib:+d.gib})
    me=await api('profile')
    history.replaceState(null,'','/space/#files')
    await render()
    modal('Папка создана',notice('«'+f.name+'» появится в корне диска Space.')+act('sh-invite:'+me.folders.findIndex(v=>v.id===f.id),'user-plus','Пригласить людей','primary')+'<a class="flat" href="'+folderLink(fullPath(f))+'">'+icon('folder-open')+'Открыть папку</a>')
   })
 }
 function permit(m){
  modal('Общие папки · '+m.username,num('Общий лимит, ГиБ','gib',m.sharedGiB||0,10240,0)+notice('Участник сможет создавать папки в пределах этого лимита и управлять доступом к ним. Значение 0 запрещает создавать новые папки. Существующие папки останутся на месте.'),'Сохранить лимит',async d=>{
   await done('shared-permit',{username:m.username,gib:+d.gib})
   toast('Лимит сохранён')
  })
 }
 function invite(f){
  modal('Пригласить в «'+f.name+'»',choices()+'<div class="pair">'+num('Мест','limit',10,1000)+duration+'</div>'+roles(),'Скопировать ссылку',async d=>{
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
   return line(m.username,(creator?'Создатель · ':'')+role(m.role),me.username===m.username?'':act('sh-member:'+i,'settings','Изменить права для '+m.username))
  }).join('')
  const links=target.invites.map((v,i)=>line(role(v.grants[f.id]),(v.expiresAt<=Date.now()?'Истекло':v.used===v.limit?'Мест нет':'До '+date(v.expiresAt))+' · '+v.used+' из '+v.limit,act('sh-revoke:'+i,'link-2-off','Закрыть приглашение'))).join('')
  modal('Доступ · '+f.name,act('sh-invite:'+me.folders.indexOf(f),'user-plus','Пригласить людей','primary')+
   '<h3>Участники</h3>'+(members||notice('Пока только владелец диска.'))+
   (links?'<h3>Приглашения в эту папку</h3>'+links:'')+
   (me.owner?notice('Приглашения сразу в несколько папок доступны в разделе «Участники».'):''))
 }
 function changeMember(n){
  const target=selected,m=target.members[n],f=me.folders.find(v=>v.id===target.id)
  modal(m.username+' · '+f.name,choices(m.role,true)+roles()+notice('Отключение закроет доступ только к этой папке. Если других папок нет, вход на диск станет недоступен.')+
   (target.manager===m.username?notice('При ограничении доступа создатель перестанет управлять папкой. Его приглашения в неё закроются.'):''),
   'Сохранить',async d=>{
    await api('shared-member',{folderId:f.id,username:m.username,role:d.role})
    await managed(f)
   })
 }
 function revoke(n){
  const target=selected,f=me.folders.find(v=>v.id===target.id)
  modal('Закрыть приглашение?',notice('Уже подключённые участники сохранят доступ.'),'Закрыть приглашение',async()=>{
   await api('shared-revoke',{folderId:f.id,id:target.invites[n].id})
   await managed(f)
  })
 }
 async function menu(f,n){
  const canManage=me.owner||f.role==='write'&&(await api('shared')).items.some(item=>item.id===f.id)
  if(me?.folders[n]!==f)return
  const controls=canManage?button('invite:'+n,'user-plus','Пригласить людей')+button('access:'+n,'users-round','Управление доступом'):notice(role(f.role)+' · Управлять доступом может создатель папки или владелец диска.')
  modal(f.name,controls+button('link:'+n,'link-2',linkLabel)+(me.owner?act('sharefolder:'+n,'link-2','Публичная ссылка','flat')+button('drop:'+n,'inbox','Запросить файлы'):''))
 }
 function folderLinkDialog(f,p){
  const internal=location.origin+'/space/'+folderLink(p)
  if(!me.owner)return present(internal,false,true)
  modal('Ссылка на папку',notice(p)+'<label>Доступ<select name="audience"><option value="members">Участники с доступом к папке</option><option value="anyone">Все, у кого есть ссылка</option></select></label>'+
   '<div id="sh-public" hidden>'+duration+'<label>Пароль<input type="password" name="password" placeholder="Необязательно" autocomplete="new-password"></label>'+notice('Эту папку можно будет скачать без аккаунта.')+'</div>','Скопировать ссылку',async d=>{
    if(d.audience==='members')return present(internal,false,true)
    const s=await api('share',{path:p,days:+d.days,password:d.password})
    present(location.origin+s.url,false)
   })
  const select=$('dialog [name=audience]')
  select.onchange=()=>$('#sh-public').hidden=select.value!=='anyone'
 }
 async function request(f,p){
  if(!me.owner)return modal('Нужны права владельца',notice('Сбор файлов без регистрации может открыть владелец диска.'))
  const target=f.workspaceId?{workspaceId:f.workspaceId}:{folderId:f.id,path:p}
  const dest=f.workspaceId?me.folders.find(m=>m.workspaceId===f.workspaceId&&m.kind==='inbox'):f
  const max=Math.floor(dest.quotaBytes/1073741824)
  const data=await api('drops')
  dropList=(data.items||[]).filter(v=>f.workspaceId?v.workspaceId===f.workspaceId:v.folderId===f.id&&(v.path||fullPath(f))===p)
  const entries=dropList.map((v,i)=>line('До '+date(v.expiresAt),size(v.usedBytes)+' из '+size(v.quotaBytes),act('sh-copydrop:'+i,'copy','Скопировать ссылку')+act('sh-revokedrop:'+i,'link-2-off','Закрыть сбор'))).join('')
  modal('Запросить файлы',notice(f.workspaceId?'Гости отправят файлы во «Входящие» пространства «'+f.workspaceName+'». Видеть их будете только вы.':'Файлы появятся в «'+p+'». Их увидят все, кому доступна эта папка.')+
   '<div class="pair">'+num('Лимит, ГиБ','gib',Math.min(max,5),max)+duration+'</div>'+
   notice('Гости смогут только отправить файлы по ссылке. Вход не требуется.')+(entries?'<h3>Действующие ссылки</h3>'+entries:''),
   'Скопировать ссылку',async d=>{
    const v=await api('drop-create',{...target,gib:+d.gib,days:+d.days})
    present(location.origin+v.url,false,false,'Гости смогут отправлять файлы до '+date(v.expiresAt)+'.')
   })
 }
 function dispatch({action:command,path:p}){
  if(command==='shared-create')return create()
  if(command==='file-history')return modal('История изменений',notice('Выбрать версию и восстановить файл может владелец диска.'))
  const f=rootAt(p)
  if(!f||p.split('/').slice(1).some(part=>!part||part==='..'||part==='.'||part.includes('\\')))return disabled()
  if(command==='folder-link')return folderLinkDialog(f,p)
  if(command==='request-files')return request(f,p)
  if(p!==fullPath(f)){
   return modal('Отдельный доступ к папке',notice('Приглашение даёт доступ ко всей общей папке. Чтобы не открывать соседние файлы, создайте отдельную общую папку и скопируйте туда материалы.')+act('sh-create','folder-plus','Создать общую папку','primary'))
  }
  if(f.workspaceId){
   return modal(f.workspaceName,notice('Участники получают доступ к пространству целиком. В нём каждому создаётся своя папка.')+'<a class="flat" href="'+SpaceUI.link(f.workspaceId)+'">'+icon('layout-grid')+'Открыть пространство</a>')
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
  case 'sh-revoke':return revoke(n)
  case 'sh-link':return present(location.origin+'/space/'+folderLink(fullPath(f)),false,true)
  case 'sh-linkitem':return folderLinkDialog(rootAt(path),path+'/'+items[n].name)
  case 'sh-drop':return request(f,fullPath(f))
  case 'sh-dropitem':return request(rootAt(path),path+'/'+items[n].name)
  case 'sh-copydrop':return copy(location.origin+dropList[n].url)
  case 'sh-revokedrop':return confirmAct('Закрыть сбор файлов?','Полученные материалы останутся на диске.','Закрыть ссылку','drop-revoke',{id:dropList[n].id})
  }
 }
 return {action,connect,shortcut,dispatch}
})()
