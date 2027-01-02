'use strict'
const $=s=>document.querySelector(s),root=$('#root'),dlg=$('dialog'),base='/_space/api/'
const esc=v=>String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]))
const icon=i=>'<svg class="icon" aria-hidden="true"><use href="/space/icons.svg#'+i+'"></use></svg>'
const act=(cmd,i,title,style='',hint=title)=>'<button type="button" class="'+(style||'square')+'" data-do="'+esc(cmd)+'" title="'+esc(hint)+'" aria-label="'+esc(title)+'">'+icon(i)+(style?esc(title):'')+'</button>'
let logo='<a class="brand" href="#files"><img src="/space/orbit.svg" width="40" height="40" alt="">Veldisk</a>'
const windows=SpaceLang.desktop?'':'<a class="windows" download href="/space/Space.exe"><svg width="16" height="16" viewBox="0 0 17 17" fill="currentColor"><path d="M0 0h8v8H0zm9 0h8v8H9zM0 9h8v8H0zm9 0h8v8H9z"/></svg> '+tr('Скачать для Windows')+'</a>'
const date=t=>t?new Date(t).toLocaleDateString(SpaceLang.locale,{day:'numeric',month:'short',year:'numeric'}):tr('Бессрочно')
function size(n){let i=0;while(n>=1024&&i<4){i++;n/=1024}return n.toLocaleString(SpaceLang.locale,{maximumFractionDigits:1})+' '+[tr('Б'),tr('КБ'),tr('МБ'),tr('ГБ'),tr('ТБ')][i]}
const role=r=>r==='write'?tr('Редактор'):tr('Читатель')
const notice=s=>'<p class="muted">'+esc(s)+'</p>'
const submit=s=>'<p role="alert"></p><button class="primary" type="submit">'+s+'</button>'
let me,info,links,items=[],seq=0,mode,path='',writable=false,timer,uploading=false
let logbook,restoring=false,partialLinks=false
const inLog=()=>mode==='history'||mode==='trash'
const screens={delivery:'Delivery',files:tr('Мой диск'),spaces:tr('Пространства'),people:tr('Участники'),links:tr('Ссылки'),history:tr('История'),trash:tr('Корзина'),backups:tr('Резервные копии')}
const url=(op,p)=>base+op+'?path='+encodeURIComponent(p)
const folderLink=p=>'#files'+p.split('/').map(encodeURIComponent).join('/')
if(!SpaceLang.desktop)fetch('/space/Space.exe',{method:'HEAD'}).then(r=>document.body.classList.toggle('noexe',!r.ok)).catch(()=>{})
function toast(text){const el=$('#toast');el.hidden=false;el.textContent=text;clearTimeout(timer);timer=setTimeout(()=>el.hidden=true,3400)}
let writes=0,dropping=0
async function api(name,payload,signal){
 if(!payload)return request(name,payload,signal)
 writes++
 try{return await request(name,payload,signal)}finally{writes--}
}
async function request(name,payload,signal){
 const r=await fetch(base+name,payload?{method:'POST',headers:{'X-Space-Language':SpaceLang.locale,'X-Space':'1','Content-Type':'application/json'},body:JSON.stringify(payload)}:{signal,headers:{'X-Space-Language':SpaceLang.locale}})
 const data=await r.json().catch(()=>({error:tr('Нет ответа от сервера')}))
 if(r.status===428&&name==='login')SpaceMFA.prompt($('.auth form'))
 if(r.status===401&&me&&name!=='login'){seq++;SpaceUI.reset();Inbox.reset();BackupUI.reset();me=null;logbook=null;links=null;items=[];info=null;$('#working').hidden=true;dlg.close();auth()}
 const backupState=!payload&&(name==='backups'||name.startsWith('backups?job='))
 if(!r.ok||data.error&&!backupState)throw Object.assign(Error(data.error||tr('Запрос не выполнен')),{status:r.status})
 return data
}
function showError(e){const a=$(dlg.open?'dialog [role=alert]':'#root [role=alert]');if(a)a.textContent=e.message;else toast(e.message)}
function modal(title,body,save,fn){
 dlg.innerHTML='<header><h2>'+esc(title)+'</h2>'+act('close','x',tr('Закрыть'))+'</header>'+(save?'<form>'+body+submit(save)+'</form>':body)
 if(save)bind($('dialog form'),fn)
 if(!dlg.open)dlg.showModal()
 $('dialog input:not([readonly])')?.focus()
}
dlg.onclose=()=>{if(!dlg.open)dlg.replaceChildren()}
function bind(f,fn){
 f.onsubmit=async e=>{
  e.preventDefault()
  const b=f.querySelector('[type=submit]')
  if(b.disabled)return
  b.disabled=true;f.querySelector('[role=alert]').textContent=''
  try{await fn(Object.fromEntries(new FormData(f)))}
  catch(e){showError(e)}finally{b.disabled=false}
 }
}
const mobileDevice=/Android|iPhone|iPad|iPod/i.test(navigator.userAgent)||
 (navigator.platform==='MacIntel'&&navigator.maxTouchPoints>1)
function shortcutButton(){
 if(SpaceLang.desktop||!mobileDevice||navigator.standalone||matchMedia('(display-mode: standalone)').matches)return ''
 return act('mobile-help','smartphone',tr('Veldisk на главном экране'),'flat shortcut-help')
}
function shortcutHelp(){
 const android=/Android/i.test(navigator.userAgent)
 const menu=android?tr('В Chrome нажмите ⋮ и выберите «Добавить на главный экран».'):tr('В Safari нажмите «Поделиться» и выберите «На экран Домой».')
 const confirm=android?tr('Подтвердите установку или создание ярлыка.'):tr('Если есть переключатель «Открывать как веб-приложение», включите его. Нажмите «Добавить».')
 modal(tr('Veldisk на главном экране'),'<ol class="shortcut-steps"><li>'+menu+'</li><li>'+confirm+'</li></ol>'+
  notice(tr('Для доступа к файлам нужен интернет. При первом запуске может понадобиться повторный вход.'))+
  act('close','check',tr('Готово'),'primary'))
}
function auth(inv,error,existing=false){
 DesktopSession?.clear()
 DiskSearch.reset()
 const workspace=!!inv?.workspaceId,token=location.hash.slice(6)
 const known=!!inv&&!!me&&!existing
 const join=!!inv&&!existing&&!known
 document.title=(inv?tr('Приглашение'):tr('Вход'))+' · Veldisk'
 const loginFields='<label>'+tr('Логин')+'<input name="username" autocomplete="username" autocapitalize="off" spellcheck="false" maxlength="63" placeholder="'+(join?tr('Латинские буквы и цифры'):tr('Ваш логин'))+'" required></label>'+
 '<label>'+tr('Пароль')+'<span class="password"><input type="password" name="password" autocomplete="'+(join?'new':'current')+'-password" '+(join?'minlength="12" maxlength="128"':'')+' placeholder="'+(join?tr('От 12 символов'):tr('Введите пароль'))+'" required>'+act('reveal','eye',tr('Показать пароль'))+'</span></label><label class="remember"><input type="checkbox" name="remember" value="yes"'+(SpaceLang.desktop?' checked':'')+'>'+tr('Запомнить меня на 30 дней')+'</label>'
 const invitation=inv?'<p class="muted">'+(workspace?tr('Пространство'):tr('Приглашение'))+' «'+esc(inv.workspaceName||inv.label)+'»</p><div class="invited">'+(inv.folders||[]).map(f=>'<div>'+icon('folder')+esc(f.name)+'<small>'+role(f.role)+'</small></div>').join('')+'</div>'+(workspace?notice(tr('Личная папка будет доступна только вам и владельцу диска.')):''):notice(SpaceLang.desktop?tr('Войдите, чтобы управлять файлами и доступом в приложении.'):tr('Файлы и общие папки на любом устройстве.'))
 const extra=SpaceLang.desktop?'':mobileDevice?(!location.hash.includes('=')?shortcutButton():''):'<div class="divider">'+tr('или')+'</div>'+windows
 const switchMode=inv?'<button type="button" class="back" id="switchLogin">'+(known?tr('Использовать другой аккаунт'):existing?tr('Создать новый аккаунт'):tr('У меня уже есть аккаунт'))+'</button>':extra
 const label=known?(me.owner?tr('Открыть на диске'):tr('Присоединиться как')+' '+esc(me.displayName||me.username)):existing?tr('Войти и присоединиться'):join?tr('Присоединиться'):tr('Войти')
 root.innerHTML='<div class="auth"><header>'+logo+SpaceLang.button+'</header><article>'+
 '<div class="auth-mark">'+icon(inv?'users-round':'hard-drive')+'</div>'+
 (error?'<h1>'+tr('Приглашение недоступно')+'</h1>'+notice(error)+'<a href="#files" class="primary">'+tr('Ко входу')+'</a>':
 '<h1>'+(known?tr('Вас пригласили'):join?tr('Создать аккаунт'):tr('Войти в Veldisk'))+'</h1>'+invitation+
 '<form>'+(known?'':loginFields)+submit(label+icon('arrow-right'))+'</form>'+switchMode)+
 '</article><footer>'+icon('lock-keyhole')+esc(location.hostname)+'</footer></div>'
 if($('#switchLogin'))$('#switchLogin').onclick=()=>auth(inv,null,!existing)
 if(!error)bind($('form'),async d=>{
  if(!known){
   d.username=d.username.trim()
   if(join)d.token=token
   me=await api(join?'join':'login',d)
  }
  if(inv&&!join&&!me.owner){
   await api(workspace?'workspace-accept':'shared-accept',{token})
   me=await api('profile')
  }
  const destination=inv?.folders?.length===1?folderLink('/'+inv.folders[0].name):'#files'
  history.replaceState(null,'',SpaceLang.route()+(workspace?SpaceUI.link(inv.workspaceId):inv?destination:location.hash||'#files'))
  await render()
  if(inv&&me){
   const folder=inv.folders?.length===1?inv.folders[0]:null
   const actions=SpaceLang.desktop?act('close','folder-open',tr('Открыть папку'),'flat'):
    notice(tr('Если Veldisk уже подключён на этом ПК, папки появятся автоматически. Для первого подключения запустите Space.exe и подтвердите вход в браузере.'))+
    act('close','folder-open',tr('Открыть в браузере'),'flat')+SharedUI.connect()+windows
   modal(folder?folder.name:tr('Диск готов'),(folder?notice(role(folder.role)):'')+actions)
  }
 })
}
function shell(){
 const nav=(id,i)=>'<a aria-label="'+esc(screens[id])+'" title="'+esc(screens[id])+'" '+(mode===id?'class="on" aria-current="page"':'')+' href="#'+id+'">'+icon(i)+'<span>'+screens[id]+'</span></a>'
 const menu=nav('files','hard-drive')+(me.owner||me.folders.some(f=>f.workspaceId)?nav('spaces','layout-grid'):'')+(me.owner?nav('people','users-round'):'')+nav('delivery','file-archive')+nav('links','link-2')+(me.owner?nav('history','clock-3')+nav('trash','trash-2')+nav('backups','shield-check'):'')
 const hint=mode==='delivery'?tr('Папка или участник'):mode==='backups'?tr('Поиск в папке снимка'):inLog()?tr('Поиск по пути или автору'):mode==='spaces'?SpaceUI.hint():mode==='files'?tr('Поиск по всему диску'):tr('Поиск')
 const search='<label class="find">'+icon('search')+'<input type="search" aria-label="'+tr('Поиск')+'" placeholder="'+hint+'">'+
  (mode==='files'?'<kbd>Ctrl K</kbd>':'')+'</label>'
 const profile='<button class="account" data-do="account" aria-label="'+esc(me.displayName||me.username)+'"><b>'+esc(me.username[0].toUpperCase())+'</b><span>'+esc(me.displayName||me.username)+'</span>'+icon('chevron-down')+'</button>'
 root.innerHTML='<div class="desk"><header class="top">'+logo+
  search+act('refresh','refresh-cw',tr('Обновить'))+act('notifications','bell',tr('Уведомления'))+SpaceLang.button+profile+
  '</header><aside class="rail"><nav>'+menu+'</nav>'+storagePanel()+'</aside><section class="pane"><div id="view"></div></section></div>'
}
function meter(n,total){return '<progress max="'+total+'" value="'+n+'"></progress><small>'+size(n)+' '+tr('из')+' '+size(total)+'</small>'}
function title(name,actions=''){return '<div class="pagehead"><h1>'+name+'</h1><div class="actions">'+actions+'</div></div>'}
function empty(i,h,txt){return '<div class="empty">'+icon(i)+'<h3>'+esc(h)+'</h3>'+notice(txt)+'</div>'}
let focusFolder='',order='name',sharedBudget
function folderSymbol(f){
 return '<svg class="folder-symbol'+(f.role==='read'?' viewer':'')+'" viewBox="0 0 48 40" aria-hidden="true">'+
  '<path fill="var(--tab)" d="M2 7Q2 3 6 3H18Q20 3 22 5L25 8H42Q46 8 46 12V32H2Z"/>'+
  '<rect fill="#fff9e8" x="5" y="11" width="38" height="22" rx="2"/>'+
  '<path fill="var(--folder)" d="M2 15H20Q22 15 24 13L26 11H43Q46 11 46 14V33Q46 37 42 37H6Q2 37 2 33Z"/>'+
  '<path fill="#fff6" d="M2 15H20Q22 15 24 13L26 11H43Q46 11 46 14Q46 12 43 12H26L24 14Q22 16 20 16H2Z"/></svg>'
}
function inspectFolder(f){
 const i=me.folders.indexOf(f)
 const actions=(f.role==='write'?DeliveryUI.button('root:'+i):'')+act('sh-link:'+i,'link-2',tr('Ссылка для участников'),'flat')+
  (me.owner?act('sh-access:'+i,'users-round',tr('Управление доступом'),'flat')+act('sh-drop:'+i,'inbox',tr('Запросить файлы'),'flat'):'')
 return '<section class="inspect"><header><h3>'+tr('Сведения о папке')+'</h3>'+act('sh-menu:'+i,'ellipsis',tr('Действия'))+'</header><div class="detail-title">'+folderSymbol(f)+'<div class="grow"><h2>'+esc(f.name)+'</h2><small>'+role(f.role)+'</small></div>'+
  '</div>'+meter(f.usedBytes,f.quotaBytes)+
  '<a class="primary" href="'+folderLink('/'+f.name)+'">'+icon('folder-open')+tr('Открыть папку')+'</a>'+actions+'</section>'
}
function storagePanel(){
 const used=me.folders.reduce((n,f)=>n+f.usedBytes,0)
 return '<div class="rail-foot"><section class="drive-storage"><h3>'+tr('Хранилище')+'</h3>'+meter(used,me.capacityBytes)+'<span class="host">'+icon('cloud')+esc(location.hostname)+'</span></section>'+
 (SpaceLang.desktop?'':'<section class="desktop-app">'+SharedUI.connect('flat connect-drive')+windows+'</section>')+'</div>'
}
function driveHome(ok,q){
 const collator=new Intl.Collator(SpaceLang.locale,{numeric:true,sensitivity:'base'})
 const folders=me.folders.filter(f=>!f.workspaceId&&!RootUI.hidden(f)&&ok(f.name))
 folders.sort((a,b)=>(order==='size'&&b.usedBytes-a.usedBytes)||collator.compare(a.name,b.name))
 const selected=folders.find(f=>f.id===focusFolder)||folders[0]
 const projects=SpaceUI.rootCards(ok,q)
 if(!selected&&!projects&&q)return ''
 const list=folders.map(f=>{
  const i=me.folders.indexOf(f)
  return '<article class="card'+(selected===f?' selected':'')+'">'+
   '<a href="'+folderLink('/'+f.name)+'">'+folderSymbol(f)+'<span class="grow"><strong>'+esc(f.name)+'</strong><small class="folder-role">'+role(f.role)+'</small></span>'+
   '<span class="usage">'+meter(f.usedBytes,f.quotaBytes)+'</span></a>'+
   '<button type="button" class="square inspect-button" aria-pressed="'+(selected===f)+'" data-do="inspect:'+i+'" title="'+tr('Сведения о папке')+'" aria-label="'+tr('Сведения о папке')+' · '+esc(f.name)+'">'+icon('info')+'</button>'+
   act('sh-menu:'+i,'ellipsis',tr('Действия с папкой «')+f.name+'»')+'</article>'
 }).join('')
 const sort=folders.length>1?act('sort','arrow-up-down',order==='name'?tr('По имени'):tr('По размеру'),'sort'):''
 const columns='<div class="folder-columns" aria-hidden="true"><span>'+tr('Имя')+'</span><span>'+tr('Доступ')+'</span><span>'+tr('Занято')+'</span></div>'
 const heading='<div class="folder-head"><h2>'+tr('Папки')+' <small>'+folders.length+'</small></h2>'+sort+'</div>'
 return '<div class="drive-home"><div class="folder-list">'+(list?heading+columns+list:'')+projects+'</div>'+
  (selected?'<aside class="detail">'+inspectFolder(selected)+'</aside>':'')+'</div>'
}
function disk(){
 let place=''
 const trail=SpaceUI.trail()||'<a href="#files">'+tr('Мой диск')+'</a>'+path.split('/').slice(1).map(s=>{place+='/'+s;return icon('chevron-right')+'<a href="'+folderLink(place)+'">'+esc(s)+'</a>'}).join('')
 const create=act('sh-create','folder-plus',tr('Создать общую папку'),'primary')
 const tools=writable?act('mkdir','folder-plus',tr('Новая папка'),'outline')+act('fm-folder','folder-up',tr('Загрузить папку'),'outline')+act('upload','upload',tr('Загрузить'),'primary'):'<small>'+tr('Только чтение')+'</small>'
 const actions=path?tools:me.owner?act('invite','user-plus',tr('Пригласить'),'outline')+create:''
 $('#view').innerHTML=title(trail,actions)+(!path?RootUI.tools():Explorer.toolbar())+'<input type="file" id="pickTree" webkitdirectory multiple hidden><input type="file" id="pick" multiple hidden><div id="rows"></div>'
 Explorer.bind()
 $('#pick').onchange=e=>upload([...e.target.files])
 if(!path&&!me.owner){
  const host=$('#view .pagehead .actions')
  const user=me.username
  if(sharedBudget?.user===user&&sharedBudget.until>Date.now()){
   if(sharedBudget.canCreate)host.innerHTML=create
  }else api('shared').then(({canCreate,budgetGiB})=>{
   canCreate=canCreate||budgetGiB>0
   if(!host.isConnected||me?.username!==user)return
   sharedBudget={user,canCreate,until:Date.now()+60000}
   if(canCreate)host.innerHTML=create
  }).catch(()=>{})
 }
 if(path&&writable)$('#view').classList.add('drop')
}
const pic=s=>/\.(jpe?g|png|webp|gif)$/i.test(s)
function fileicon(f){return icon(f.dir?'folder':pic(f.name)?'image':/\.(zip|7z|rar)$/i.test(f.name)?'file-archive':/\.(mp4|mov|avi)$/i.test(f.name)?'film':/\.(wav|mp3)$/i.test(f.name)?'music':'file-text')}
function memberPills(fs){return SpaceUI.pills(fs).map(f=>'<span class="pill">'+esc(f.name)+(f.workspace?icon('layout-grid'):f.role==='read'?icon('eye'):'')+'</span>').join('')}
const seenAt=new Intl.DateTimeFormat(SpaceLang.locale,{dateStyle:'short',timeStyle:'short'})
const clientTarget=c=>c.channel?c.available:info?.currentVersion
function compareVersion(a,b){
 const valid=v=>/^\d+\.\d+\.\d+$/.test(v)
 if(!valid(a)||!valid(b))return null
 const left=a.split('.').map(Number),right=b.split('.').map(Number)
 for(let i=0;i<3;i++)if(left[i]!==right[i])return left[i]-right[i]
 return 0
}
const needsUpdate=c=>compareVersion(clientTarget(c),c.version)>0
const hasUpdate=m=>m.clients?.some(needsUpdate)
const pendingDrive=c=>!c.mountedAt&&c.lastSeen>0&&(compareVersion(c.version,'0.16.0')??-1)>=0
const staleClient=c=>!c.lastSeen||Date.now()-c.lastSeen>600000
const needsHelp=c=>!staleClient(c)&&(pendingDrive(c)||c.updateState==='failed'||(c.updateState==='manual'&&needsUpdate(c)))
const updateFilter=()=>document.querySelector('.client-bar .update-filter[aria-pressed=true]')?.dataset.do||''
function updateLabel(c){
 const states={manual:tr('Обновление вручную'),checking:tr('Идёт проверка'),downloading:tr('Скачивается обновление'),
  ready:tr('Готово к установке'),transfer:tr('Ждёт окончания передачи'),files:tr('Ждёт закрытия файлов'),
  deferred:tr('Установка отложена'),failed:tr('Сбой обновления'),wave:tr('Ожидает своей очереди'),trial:tr('Проверяется запуск')}
 if(staleClient(c))return tr('Давно нет связи')
 if(c.updateState==='idle'&&needsUpdate(c))return tr('Ожидает проверки')
 return Object.hasOwn(states,c.updateState)?states[c.updateState]:''
}
const logoutLabel=SpaceLang.desktop?tr('Выйти в этом окне'):tr('Выйти из аккаунта')
const updateHelp=()=>act('updateHelp','info',tr('Как обновить Veldisk'),'update-help')
function clientBar(filtered){
 const clients=info.members.flatMap(m=>m.clients||[])
 const people=info.members.filter(m=>m.clients?.length).length
 const filter=(key,label,count)=>count?'<button type="button" class="update-filter" data-do="'+key+'" aria-pressed="'+(filtered===key)+'">'+label+' · '+count+'</button>':''
 const progress=tr('Установки')+' · '+clients.length+'   /   '+tr('Участники')+' · '+people
 return '<div class="client-bar"><span title="'+tr('Установки за последние 30 дней')+'">'+icon('monitor')+progress+'</span>'+
  filter('updates',tr('Есть обновление'),clients.filter(needsUpdate).length)+
  filter('attention',tr('Требуют внимания'),clients.filter(needsHelp).length)+updateHelp()+'</div>'
}
function devices(clients){
 if(!clients?.length)return '<small class="devices">'+tr('Нет данных о подключении ПК')+'</small>'
 function client(c){
  const date=new Date(c.lastSeen),known=c.lastSeen>0&&Number.isFinite(date.getTime())
  const seen=known?'<time datetime="'+date.toISOString()+'" title="'+tr('Последнее подключение')+'" aria-label="'+tr('Последнее подключение')+' '+seenAt.format(date)+'">'+icon('clock-3')+seenAt.format(date)+'</time>':''
  const mount=c.mountedAt?tr('Диск подключался')+' · '+seenAt.format(new Date(c.mountedAt)):pendingDrive(c)?tr('Подключение диска не подтверждено'):''
  const detail=[mount,updateLabel(c)].filter(Boolean).join(' · ')
  const state=detail?'<span class="update-state'+(needsHelp(c)?' attention':'')+'">'+esc(detail)+'</span>':''
  return '<span class="device"><span class="version'+(needsUpdate(c)?' outdated':'')+'">'+icon('monitor')+esc(c.version)+'</span>'+state+seen+'</span>'
 }
 const ordered=[...clients].sort((a,b)=>Number(needsHelp(b))-Number(needsHelp(a))||Number(needsUpdate(b))-Number(needsUpdate(a)))
 const first=client(ordered[0])
 if(clients.length===1)return '<div class="devices">'+first+'</div>'
 return '<details class="devices"><summary>'+first+'<span class="more-devices">'+tr('Ещё')+' '+(clients.length-1)+icon('chevron-down')+'</span></summary>'+ordered.slice(1).map(client).join('')+'</details>'
}
function memberRow(m,i){
 const update=hasUpdate(m)?'<span class="outdated">'+tr('Есть обновление')+'</span>':''
 return '<div class="row member" data-member="'+esc(m.username)+'"><b>'+esc(m.username[0].toUpperCase())+'</b><div class="grow"><div class="member-title"><strong>'+esc(m.displayName||m.username)+'</strong>'+update+'</div>'+devices(m.clients)+'</div><div class="tags">'+(m.owner?tr('Владелец'):memberPills(m.folders))+'</div>'+(m.owner?'':act('access:'+i,'settings',tr('Настроить доступ')))+'</div>'
}
const actions={snapshot:tr('Резервная копия'),delete:tr('Удаление'),replace:tr('Изменение'),create:tr('Загрузка'),mkdir:tr('Новая папка'),move:tr('Перемещение'),copy:tr('Копирование'),restore:tr('Восстановление')}
const filename=p=>p.split('/').pop()
const clock=new Intl.DateTimeFormat(SpaceLang.locale,{hour:'2-digit',minute:'2-digit'})
function logView(data,filtered){
 const trash=mode==='trash'
 const capacity=data.limitBytes>0?'<div class="quota">'+tr('Корзина и версии')+meter(data.usedBytes,data.limitBytes)+'</div>':''
 const description=trash?tr('Восстановите файл или папку вместе со всем содержимым.'):tr('Здесь видны действия всех участников диска.')
 const filter=trash?'':'<button type="button" class="update-filter" aria-pressed="'+filtered+'" data-do="versions">'+icon('refresh-cw')+tr('Можно восстановить')+'</button>'
 return title(screens[mode],capacity)+'<div class="log-bar">'+notice(description+' '+tr('Срок хранения удалённых файлов и версий —')+' '+data.days+' '+tr('дн.'))+filter+'</div><div id="rows"></div>'
}
function logRows(ok,q){
 const trash=mode==='trash',filtered=$('[data-do=versions]')?.getAttribute('aria-pressed')==='true'
 const now=new Date(),yesterday=new Date()
 yesterday.setDate(now.getDate()-1)
 let html='',group=''
 for(const [i,x] of logbook.items.entries()){
  const action=actions[x.action]||tr('Изменение')
  if(filtered&&!x.canRestore||!ok([x.path,x.to,x.username,action].join(' ')))continue
  const when=new Date(x.at),day=when.toDateString(),to=x.to&&x.to!==x.path?x.to:''
  if(group!==day){
   group=day
   html+='<h3 class="day">'+(day===now.toDateString()?tr('Сегодня'):day===yesterday.toDateString()?tr('Вчера'):date(x.at))+'</h3>'
  }
  const name=filename(to||x.path)
  const where=to?x.path+' → '+to:x.path.slice(0,x.path.lastIndexOf('/'))||'/'
  const meta=[action,x.username]
  if(x.canRestore&&!x.dir&&Number.isFinite(x.size))meta.push(size(x.size))
  if(x.canRestore&&x.expiresAt)meta.push(tr('Хранится до')+' '+date(x.expiresAt))
  const buttons=x.canRestore?'<div class="log-actions">'+act('restore:'+i,'refresh-cw',tr('Восстановить'),'recover')+act('purge:'+i,'trash-2',tr('Удалить навсегда'))+'</div>':''
  html+='<div class="row log-row"><time datetime="'+when.toISOString()+'" title="'+seenAt.format(when)+'">'+clock.format(when)+'</time><b>'+fileicon({name,dir:x.dir})+'</b>'+
   '<div class="grow"><strong>'+esc(name)+'</strong><small class="where" title="'+esc(where)+'">'+esc(where)+'</small><small>'+esc(meta.filter(Boolean).join(' · '))+'</small></div>'+buttons+'</div>'
 }
 if(!html){
  if(q||filtered)html=empty('search',tr('Ничего не найдено'),logbook.next?tr('Проверьте более ранние записи.'):tr('Измените запрос или сбросьте фильтр.'))
  else html=trash?empty('trash-2',tr('Корзина пуста'),tr('Сюда попадут файлы и папки, удалённые участниками.')):empty('clock-3',tr('Изменений пока нет'),tr('Здесь появятся записи о работе с файлами.'))
 }
 return html+(logbook.next?act('earlier','chevron-down',tr('Показать более ранние записи'),'outline earlier'):'')
}
async function earlier(){
 const version=seq,button=$('[data-do=earlier]'),book=logbook
 if(!button||book.loading||!book.next)return
 book.loading=true;button.disabled=true
 try{
  const data=await api(mode+'?before='+encodeURIComponent(logbook.next))
  if(version!==seq||!me)return
  logbook.expanded=true
  logbook.items.push(...(data.items||[]));logbook.next=data.next;rows()
 }finally{book.loading=false;button.disabled=false}
}
function restoreEntry(x){
 const target=x.to||x.path,name=filename(target),previous=x.action==='replace'||!!x.to
 modal(previous?tr('Вернуть предыдущую версию?'):x.dir?tr('Восстановить папку?'):tr('Восстановить файл?'),
  notice(target)+notice(tr('Если это имя уже занято, Veldisk сохранит отдельную копию. Содержимое увидят все, кому доступна папка.')),tr('Восстановить'),async()=>{
   if(restoring)throw Error(tr('Дождитесь окончания восстановления.'))
   const box=$('#working'),owner=me.username
   restoring=true
   box.innerHTML=icon('refresh-cw')+'<span>'+tr('Восстанавливаем')+' '+esc(name)+'</span>'
   box.hidden=false;dlg.close()
   try{
    const result=await api('restore',{id:x.id})
    if(me?.username!==owner)return
    if(!dlg.open&&!uploading&&inLog())await render()
    toast(tr('Восстановлено ·')+' '+result.path)
   }catch(e){if(me?.username===owner)toast(e.message)}
   finally{box.hidden=true;box.replaceChildren();restoring=false}
  })
}
function linkRows(ok,q){
 let privateRows='',externalRows=''
 for(const [i,s] of links.entries()){
  if(!ok([s.path,s.name,s.creator].join(' ')))continue
  const expired=s.expiresAt>0&&s.expiresAt<=Date.now()
  const details=[s.creator,s.pending?tr('Идёт загрузка'):'',s.protected?tr('С паролем'):'',expired?tr('Срок истёк'):s.expiresAt?tr('До')+' '+date(s.expiresAt):tr('Без срока')]
  const html='<div class="row share-row"><b>'+icon(s.pending?'cloud-upload':'link-2')+'</b><div class="grow"><strong>'+esc(s.name||filename(s.path))+'</strong><small>'+esc(s.path)+'</small><small>'+esc(details.filter(Boolean).join(' · '))+'</small></div>'+
   (expired?'':act('copy:'+i,'copy',tr('Скопировать ссылку')))+act('unshare:'+i,'link-2-off',tr('Закрыть ссылку'))+'</div>'
  if(s.public)externalRows+=html
  else privateRows+=html
 }
 const list=(privateRows?'<h3>'+tr('Для участников с доступом к папке')+'</h3>'+privateRows:'')+(externalRows?'<h3>'+tr('Без входа в Veldisk')+'</h3>'+externalRows:'')
 if(!links.length&&partialLinks)return notice(tr('В доступном разделе ссылок пока нет.'))
 if(!links.length&&!q)return empty('link-2',tr('Ссылок пока нет'),tr('Нажмите на значок ссылки рядом с файлом, чтобы поделиться им.'))
 return list
}
const openDevices=()=>new Set(Array.from(document.querySelectorAll('details.devices[open]'),el=>el.closest('.member').dataset.member))
function rows(opened=openDevices()){
 const q=$('.find input').value.trim().toLocaleLowerCase()
 const ok=s=>s.toLocaleLowerCase().includes(q)
 let html=''
 if(mode==='files'&&!path){
  html=driveHome(ok,q)
 }else if(mode==='spaces'){
  html=SpaceUI.rows(ok,q)
 }else if(mode==='files'){
  html=Explorer.rows(ok)
  if(!items.length&&!q)html=empty(writable?'cloud-upload':'folder-open',tr('В папке пока пусто'),writable?tr('Перетащите файлы сюда или нажмите «Загрузить».'):tr('Здесь появятся файлы от участников.'))
 }else if(mode==='people'){
  const invites=info.invites.map((v,i)=>v.workspaceId||!ok([v.label,...(v.accepted||[])].join(' '))?'':'<div class="row"><b>'+icon('link-2')+'</b><div class="grow"><strong>'+esc(v.label)+'</strong><small>'+(v.expiresAt<=Date.now()?tr('Истекло'):v.used===v.limit?tr('Мест нет'):tr('До')+' '+date(v.expiresAt))+' · '+v.used+' '+tr('из')+' '+v.limit+'</small>'+(v.accepted?.length?'<details class="accepted"><summary>'+tr('Приняли приглашение')+' · '+v.accepted.length+'</summary>'+esc(v.accepted.join(', '))+'</details>':'')+'</div><div class="tags">'+memberPills(me.folders.filter(f=>v.grants?.[f.id]).map(f=>({...f,role:v.grants[f.id]})))+'</div>'+act('revoke:'+i,'link-2-off',tr('Закрыть приглашение'))+'</div>').join('')
  const filtered=updateFilter()
  if(invites&&!filtered)html+='<h3>'+tr('Приглашения')+'</h3>'+invites
  const users=info.members.map((m,i)=>ok(m.username)&&(!filtered||(filtered==='attention'?m.clients?.some(needsHelp):hasUpdate(m)))?memberRow(m,i):'').filter(Boolean)
  if(users.length)html+='<h3>'+tr('На диске ·')+' '+users.length+(users.length<info.members.length?' '+tr('из')+' '+info.members.length:'')+'</h3>'+users.join('')
 }else html=inLog()?logRows(ok,q):linkRows(ok,q)
 $('#rows').innerHTML=html||empty('search',tr('Ничего не найдено'),tr('Попробуйте другое название.'))
 if(mode==='files'&&path)Explorer.sync()
 if(opened.size)document.querySelectorAll('details.devices').forEach(el=>{el.open=opened.has(el.closest('.member').dataset.member)})
}
async function render(snapshot=null){
 DiskSearch.reset()
 DeliveryUI.reset()
 BackupUI.release()
 const id=++seq
 let hash=location.hash.slice(1)
 if(hash.startsWith('join=')){
  SpaceUI.reset()
  try{
   const inv=await api('inspect',{token:hash.slice(5)})
   if(!me){const current=await api('profile').catch(()=>null);if(id===seq)me=current}
   if(id===seq)auth(inv)
  }
  catch(e){if(id===seq)auth(null,e.message)}
  return
 }
 if(!me){auth();return}
 if(me.owner)BackupUI.resume()
 const transferring=me.owner&&hash==='team-transfer'
 if(transferring){hash='people';history.replaceState(null,'',SpaceLang.route()+'#people')}
 const shortcut=SharedUI.shortcut(hash)
 const selectedFile=shortcut&&['browse-file','share-file','send-file'].includes(shortcut.action)
 if(shortcut){
  hash=shortcut.action==='file-history'&&me.owner?'history':'files'
  if(selectedFile)hash=folderLink(shortcut.path.slice(0,shortcut.path.lastIndexOf('/'))).slice(1)
  history.replaceState(null,'',SpaceLang.route()+'#'+hash)
 }
 const reloading=mode===hash&&inLog()
 const versions=snapshot?.versions===true||reloading&&$('[data-do=versions]')?.getAttribute('aria-pressed')==='true'
 const query=shortcut?.action==='file-history'?shortcut.path:reloading?$('.find input')?.value:''
 mode=SpaceUI.route(hash)?'spaces':DeliveryUI.route(hash)?'delivery':hash==='links'||me.owner&&['people','history','trash','backups'].includes(hash)?hash:'files'
 try{path=hash.startsWith('files/')?decodeURIComponent(hash.slice(5)):''}catch{path=''}
 const f=me.folders.find(f=>f.name===path.split('/')[1])
 writable=f?.role==='write'
 document.title=(path.split('/').pop()||screens[mode])+' · Veldisk'
 if(snapshot){
  Explorer.applyPreferences(snapshot.files)
  order=snapshot.order==='size'?'size':'name'
  focusFolder=Number.isInteger(snapshot.focus)?me.folders[snapshot.focus]?.id||'':''
  SpaceUI.restoreTab(snapshot.workspace)
 }
 const filtered=snapshot?.filter||updateFilter()
 const expanded=openDevices()
 shell()
 const v=$('#view')
 v.innerHTML='<div class="loading">'+tr('Загрузка…')+'</div>'
 try{
  if(mode==='delivery'){
   Inbox.refresh()
   await DeliveryUI.mount(v,id,hash)
   DesktopSession?.ready(id,snapshot)
   return
  }else if(mode==='backups'){
   Inbox.refresh()
   await BackupUI.mount(v,id)
   DesktopSession?.ready(id,snapshot)
   return
  }else if(mode==='files'){
   const data=path?await api('files?path='+encodeURIComponent(path)):{items:[]}
   if(id!==seq)return
   items=data.items;disk()
  }else if(mode==='spaces'){
   const page=await SpaceUI.load(id)
   if(id!==seq||!me)return
   v.innerHTML=page
  }else if(mode==='people'){
   const data=await api('people')
   if(id!==seq)return
   info=data;v.innerHTML=title(tr('Участники'),TeamUI.button()+HealthUI.button()+GroupsUI.buttons()+act('invite','user-plus',tr('Пригласить'),'primary'))+clientBar(filtered)+'<div id="rows"></div>'
  }else if(inLog()){
   const data=await api(mode)
   if(id!==seq)return
   logbook={...data,items:data.items||[]};v.innerHTML=logView(data,versions)
   if(query)$('.find input').value=query
  }else{
   const [quick,external]=await Promise.allSettled([api('quick-links'),me.owner?api('shares'):null])
   if(id!==seq||!me)return
   if(quick.status==='rejected'&&(!me.owner||external.status==='rejected'))throw quick.reason
   links=[...(quick.value?.items||[]).map(s=>({...s,quick:true})),...(external.value?.items||[]).map(s=>({...s,public:true,quick:false}))]
   partialLinks=quick.status==='rejected'||external.status==='rejected'
   const warning=partialLinks?'<div role="alert">'+tr('Не удалось загрузить')+' '+(quick.status==='rejected'?tr('ссылки для участников'):tr('ссылки без входа'))+tr('. Обновите список.')+'</div>':''
   v.innerHTML=title(tr('Ссылки'))+notice(tr('Ссылками Veldisk Drop можно управлять через значок Veldisk рядом с часами в Windows.'))+warning+'<div id="rows"></div>'
  }
  $('.find input').oninput=()=>rows();rows(expanded)
  Inbox.refresh()
  if(transferring)await TeamUI.open()
  if(mode==='files')DiskSearch.bind()
  if(selectedFile){
   const index=items.findIndex(f=>!f.dir&&path+'/'+f.name===shortcut.path)
   if(index<0)modal(tr('Файл недоступен'),notice(tr('Проверьте, завершена ли отправка и есть ли у вас доступ к файлу.')))
   else if(shortcut.action==='send-file')await Inbox.send(shortcut.path)
   else if(shortcut.action==='share-file')await action('share:'+index)
   else{
    const target=$('[data-do="share:'+index+'"]')?.closest('.row')
    if(target){target.scrollIntoView({block:'center'});target.style.background='rgba(75,132,244,.16)';target.querySelector('.entry')?.focus()}
   }
  }else if(shortcut&&hash==='files')await SharedUI.dispatch(shortcut)
  DesktopSession?.ready(id,snapshot)
 }catch(e){if(id===seq)v.innerHTML=empty('circle-alert',e.message,'')+act('refresh','refresh-cw',tr('Повторить'),'outline')}
}
function grants(defaults,title=tr('Доступ к папкам'),emptyLabel=tr('Нет доступа')){
 return '<h3>'+title+'</h3>'+me.folders.map((f,i)=>f.workspaceId?'':'<label class="permission">'+icon('folder')+'<span>'+esc(f.name)+'</span><select name="folder'+i+'">'+[['',emptyLabel],['read',tr('Читатель')],['write',tr('Редактор')]].map(([key,v])=>'<option value="'+key+'" '+(defaults[f.id]===key?'selected':'')+'>'+v+'</option>').join('')+'</select></label>').join('')+notice(tr('Читатель может смотреть и скачивать. Редактор может также добавлять, менять и удалять файлы.'))
}
function choices(d){return Object.fromEntries(me.folders.map((f,i)=>[f.id,!f.workspaceId&&d['folder'+i]]).filter(x=>x[1]))}
const duration='<label>'+tr('Срок, дней')+'<input type="number" min="1" max="30" name="days" value="7" required></label>'
async function copy(s){await navigator.clipboard.writeText(s)
 if(dlg.open&&$('dialog [data-do=clipboard]'))$('dialog [data-do=clipboard]').innerHTML=icon('check')+tr('Скопировано')
 else toast(tr('Ссылка скопирована'))}
function present(link,once,internal=false,description=""){
 modal(tr('Ссылка готова'),notice(description|| (once?tr('Скопируйте её сейчас. Позже можно будет только закрыть приглашение.'):internal?tr('Чтобы открыть ссылку, получателю нужно войти в Veldisk и иметь доступ к этой папке.'):tr('По ссылке можно открывать и скачивать файлы.')))+'<input readonly aria-label="'+tr('Ссылка')+'" value="'+esc(link)+'">'+act('clipboard','copy',tr('Скопировать ссылку'),'primary'))
 $('dialog input').select()
 copy(link).catch(()=>{})
}
function invite(){
 modal(tr('Пригласить на диск'),'<label>'+tr('Название приглашения')+'<input name="label" maxlength="100" required value="'+tr('Команда')+'"></label><div class="pair"><label>'+tr('Мест')+'<input type="number" name="limit" min="1" max="1000" required value="40"></label>'+duration+'</div>'+grants({common:'write'}),tr('Создать ссылку'),async d=>{
  const g=choices(d);if(!Object.keys(g).length)throw Error(tr('Выберите хотя бы одну папку.'))
  const r=await api('invite',{label:d.label,days:+d.days,limit:+d.limit,grants:g})
  present(location.origin+'/space/#join='+r.token,true)
  if(mode==='people')await render()
 })
 AccessPreview.attach()
}
async function done(op,data){await api(op,data);dlg.close();await render()}
function confirmAct(title,body,save,op,d){modal(title,notice(body),save,()=>done(op,d));$('dialog [type=submit]').classList.add('danger')}
function nameModal(f){
 modal(f?tr('Переименовать'):tr('Новая папка'),'<label>'+tr('Название')+'<input name="name" required maxlength="240" value="'+esc(f?.name)+'"></label>',f?tr('Сохранить'):tr('Создать'),d=>{
  let s=d.name.trim()
  if(!s||s==='.'||s==='..'||/[\\/:*?"<>|]/.test(s))throw Error(tr('Укажите допустимое имя.'))
  const p=path+'/'+s
  return f?done('move',{path:path+'/'+f.name,to:p}):done('mkdir',{path:p})
 })
 $('dialog input').select()
}
async function action(command){
 const [op,n]=command.split(':'),f=items[n],p=path+'/'+f?.name
 if(op==='delivery-root')return DeliveryUI.compose('/'+me.folders[n].name)
 if(op==='delivery-sub'&&f?.dir&&writable)return DeliveryUI.compose(p)
 if(op.startsWith('fm-'))return Explorer.action(op,n)
 if(op.startsWith('ws-'))return SpaceUI.action(op,n)
 if(op.startsWith('team-'))return TeamUI.action(op,n)
 if(op.startsWith('grp-'))return GroupsUI.action(op,n)
 if(op==='sh-create')sharedBudget=null
 if(op.startsWith('sh-'))return SharedUI.action(op,n)
 switch(op){
 case 'reveal':{const i=$('[name=password]');i.type=i.type==='password'?'text':'password';$('.password button').innerHTML=icon(i.type==='password'?'eye':'eye-off');break}
 case 'inspect':{
  const chosen=me.folders[n]
  const panel=$('.detail .inspect')
  if(!panel||!chosen)return
  focusFolder=chosen.id
  for(const button of document.querySelectorAll('.inspect-button')){
   const active=button.dataset.do===command
   button.setAttribute('aria-pressed',String(active))
   button.closest('.card').classList.toggle('selected',active)
  }
  panel.outerHTML=inspectFolder(chosen)
  break
 }
 case 'sort':
  order=order==='name'?'size':'name'
  rows();$('.folder-head .sort')?.focus();break
 case 'refresh':sharedBudget=null;if(DiskSearch.refresh())break;me=await api('profile');await render();break
 case 'close':dlg.close();break
 case 'mfa':await SpaceMFA.settings();break
 case 'health':await HealthUI.open();break
 case 'notifications':await Inbox.open();break
 case 'notice-prefs':return Inbox.settings()
 case 'notice-all':return Inbox.selectAll(true)
 case 'notice-none':return Inbox.selectAll(false)
 case 'notice-file':return Inbox.send(p)
 case 'mobile-help':shortcutHelp();break
 case 'account':
  modal(me.displayName||me.username,notice((me.owner?tr('Владелец'):tr('Участник'))+' · '+location.hostname)+
   act('name-case','settings',tr('Регистр логина'),'flat')+Inbox.button()+shortcutButton()+SharedUI.connect()+act('mfa','lock-keyhole',tr('Двухфакторная защита'),'flat')+
   (me.owner?'<a class="flat" href="#backups">'+icon('shield-check')+screens.backups+'</a>'+HealthUI.button():'')+windows+
   '<a class="flat" href="'+SpaceLang.route('connect.html')+'">'+icon('monitor')+tr('Устройства')+'</a>'+updateHelp()+
   (SpaceLang.desktop?notice(tr('Диск в Проводнике останется подключён.')):'')+
   act('logout','log-out',logoutLabel,'flat')+act('logout-all','log-out',tr('Завершить все сеансы'),'flat'))
  break
 case 'attention':
 case 'updates':{
  const active=updateFilter()
  document.querySelectorAll('.client-bar .update-filter').forEach(button=>button.setAttribute('aria-pressed',String(active!==op&&button.dataset.do===op)))
  rows(openDevices());break
 }
 case 'updateHelp':{
  const steps=notice(tr('В меню Veldisk рядом с часами выберите «Проверить обновления». Дождитесь завершения передач и закройте файлы на диске. Для установки закройте окно приложения кнопкой ×, даже если оно свёрнуто.'))+
   notice(tr('В разделе «Устройства» владелец видит причину ожидания и время следующей проверки, если клиент их сообщил. После 10 минут без связи статус считается устаревшим.'))
  modal(tr('Как обновить Veldisk'),SpaceLang.desktop?steps:steps+
   notice(tr('Для версий до 0.5.0 и клиентов без автообновления установите новую версию вручную.'))+
   '<ol class="update-steps"><li>'+tr('Закройте открытые файлы и дождитесь, пока Veldisk отправит все изменения.')+'</li><li>'+tr('Нажмите правой кнопкой на значок Veldisk рядом с часами и выберите «Отключить и выйти».')+'</li><li>'+tr('Скачайте и запустите новую версию Space.exe.')+'</li></ol>'+windows+
   (document.body.classList.contains('noexe')?notice(tr('Скачать Space.exe с этого сервера пока нельзя. Попросите файл у владельца диска.')):'')+
   notice(tr('Старые клиенты не передают номер версии. Если вы пользуетесь только браузером, обновлять ничего не нужно.')));break
 }
 case 'name-case':
  modal(tr('Регистр логина'),notice(tr('Можно изменить только регистр букв. Файлы и права останутся прежними.'))+
   '<label>'+tr('Логин')+'<input autocomplete="off" name="displayName" maxlength="63" spellcheck="false" required value="'+esc(me.displayName||me.username)+'"></label>',tr('Сохранить'),async d=>{
    if(d.displayName.toLowerCase()!==me.username)throw Error(tr('Можно изменить только регистр букв.'))
    await api('name-case',d)
    me.displayName=d.displayName
    dlg.close()
    await render()
   })
  break
 case 'logout-all':
  if(uploading)return toast(tr('Дождитесь завершения загрузки.'))
  if(restoring||BackupUI.restoring())return toast(tr('Дождитесь окончания восстановления.'))
  modal(tr('Завершить все сеансы'),notice(tr('Придётся войти заново в приложении и браузерах на всех устройствах. Диски в Проводнике останутся подключёнными.')),
   tr('Завершить все сеансы'),()=>action('logout-all-confirmed'))
  break
 case 'logout':
  if(uploading)return toast(tr('Дождитесь завершения загрузки.'))
  if(restoring)return toast(tr('Дождитесь окончания восстановления.'))
  if(SpaceLang.desktop||BackupUI.restoring()){
   const drive=SpaceLang.desktop?notice(tr('Диск в Проводнике останется подключён.'))+notice(tr('Чтобы отключить диск, выберите «Отключить и выйти» в меню Veldisk рядом с часами.')):''
   modal(tr('Выйти из аккаунта?'),drive+(BackupUI.restoring()?notice(tr('Восстановление может прерваться.')):''),
    logoutLabel,()=>action('logout-confirmed'))
   break
  }
  return action('logout-confirmed')
 case 'logout-all-confirmed':
 case 'logout-confirmed':await api(op==='logout-all-confirmed'?'logout-all':'logout',{});focusFolder='';sharedBudget=null;seq++;SpaceUI.reset();Inbox.reset();BackupUI.reset();me=null;info=null;links=null;logbook=null;items=[];$('#working').hidden=true;dlg.close();history.replaceState(null,'',SpaceLang.route());auth();break
 case 'invite':invite();break
 case 'access':{
  const m=info.members[n]
  const joined=m.folders.filter(f=>f.workspaceId)
  modal(tr('Доступ ·')+' '+(m.displayName||m.username),GroupsUI.personal(m)+SpaceUI.memberships(joined)+act('sh-permit:'+n,'folder-plus',tr('Создание общих папок ·')+' '+(m.sharedGiB?m.sharedGiB+' '+tr('ГиБ'):tr('выключено')),'flat')+act('remove:'+n,'user-round',tr('Отключить участника'),'flat red'),tr('Сохранить'),d=>{
   const g=choices(d)
   if(!Object.keys(g).length&&!joined.length&&!m.groups?.length)throw Error(tr('Выберите папку или отключите участника.'))
   return done('member',{username:m.username,grants:g,groupRev:m.groupRev||''})
  })
  AccessPreview.attach(m);break
 }
 case 'remove':confirmAct(tr('Отключить участника?'),(info.members[n].displayName||info.members[n].username)+' '+tr('потеряет доступ ко всем папкам. Этот логин останется занят.')+' '+tr('Скачанные ранее копии останутся у участника.'),tr('Отключить'),'member',{username:info.members[n].username,grants:{},disable:true});break
 case 'revoke':confirmAct(tr('Закрыть приглашение?'),info.invites[n].label+' '+tr('· Уже подключённые участники сохранят доступ.'),tr('Закрыть приглашение'),'revoke',{id:info.invites[n].id});break
 case 'upload':$('#pick').click();break
 case 'mkdir':nameModal();break
 case 'more':modal(f.name,(f.dir&&writable?DeliveryUI.button('sub:'+n):'')+(!f.dir&&writable?Inbox.sendButton(n):'')+Explorer.options(f,n)+(!f.dir?'<a class="flat" href="'+url('download',p)+'">'+icon('download')+tr('Скачать')+'</a>':'')+SpaceUI.publishButton(f,n,true)+(me.owner&&f.dir?act('sh-dropitem:'+n,'inbox',tr('Запросить файлы'),'flat'):'')+(writable?act('rename:'+n,'pencil',tr('Переименовать'),'flat')+act('delete:'+n,'trash-2',tr('Удалить'),'flat red'):''));break
 case 'preview':modal(f.name,'<img class="preview" alt="" src="'+url('preview',p)+'"><a class="flat" href="'+url('download',p)+'">'+icon('download')+tr('Скачать')+'</a>');break
 case 'rename':nameModal(f);break
 case 'delete':confirmAct(tr('Переместить в корзину?'),f.name+(f.dir?' '+tr('и всё содержимое папки'):'')+' '+tr('исчезнет у всех участников. Владелец диска сможет восстановить удалённое.'),tr('В корзину'),'delete',{path:p});break
 case 'versions':{
  const b=$('[data-do=versions]')
  b.setAttribute('aria-pressed',String(b.getAttribute('aria-pressed')!=='true'));rows();break
 }
 case 'earlier':await earlier();break
 case 'restore':restoreEntry(logbook.items[n]);break
 case 'purge':{
  const x=logbook.items[n]
  confirmAct(tr('Удалить навсегда?'),(x.to||x.path)+' '+tr('· Эта копия исчезнет без возможности восстановления. Текущие файлы на диске останутся на месте.'),tr('Удалить навсегда'),'purge',{id:x.id});break
 }
 case 'sharefolder':
 case 'share':{
  const file=op==='share'?p:'/'+me.folders[n].name
  const folder=op==='sharefolder'||f.dir
  const audience=me.owner&&!folder?'<label>'+tr('Доступ')+'<select name="audience"><option value="members">'+tr('Участники с доступом к папке')+'</option><option value="anyone">'+tr('Все, у кого есть ссылка')+'</option></select></label>':''
  const extra=me.owner?'<div id="external"><label>'+tr('Пароль для ссылки')+'<input type="password" placeholder="'+tr('Необязательно')+'" name="password" autocomplete="new-password"></label>'+notice(tr('Получатели смогут скачать содержимое без регистрации. Если зададите пароль, передайте его отдельно.'))+'</div>':''
  modal(tr('Поделиться'),notice(file)+audience+duration+extra+'<p class="muted" id="internal">'+tr('Ссылка откроется только у тех, кто вошёл в Veldisk и уже имеет доступ к папке.')+'</p>',tr('Создать ссылку'),async d=>{
   const external=me.owner&&(folder||d.audience==='anyone')
   const s=external?await api('share',{path:file,days:+d.days,password:d.password}):await api('quick-link',{path:file,days:+d.days,public:false,password:''})
   present(location.origin+s.url,false,!external)
  })
  const select=$('dialog [name=audience]')
  const sync=()=>{
   const external=folder||select?.value==='anyone'
   if($('#external'))$('#external').hidden=!external
   $('#internal').hidden=external
  }
  if(select)select.onchange=sync
  sync();break
 }
 case 'copy':await copy(location.origin+links[n].url);break
 case 'clipboard':$('dialog input').select();await copy($('dialog input').value);break
 case 'unshare':confirmAct(tr('Закрыть ссылку?'),links[n].name+' '+tr('· По этой ссылке больше нельзя будет скачать файлы.'),tr('Закрыть ссылку'),links[n].quick?'quick-revoke':'unshare',{id:links[n].id});break
 }
}
async function upload(batch,folders=[],dest=path){
 if(!batch.length&&!folders.length)return
 if(uploading)return toast(tr('Дождитесь завершения загрузки.'))
 if(!writable||mode!=='files'||!path)return toast(tr('Сначала откройте папку с правом записи.'))
 uploading=true
 const box=$('#transfer'),user=me.username
 box.hidden=false
 try{
  for(const dir of folders){
   if(me?.username!==user)throw Error(tr('Операция прервана.'))
   box.innerHTML='<strong>'+esc(dir)+'</strong><progress></progress>'
   await api('mkdir',{path:dest+'/'+dir})
  }
  for(const [i,entry] of batch.entries()){
   if(me?.username!==user)throw Error(tr('Операция прервана.'))
   const f=entry.file||entry,relative=entry.relative||f.name
   box.innerHTML='<strong>'+(i+1)+' / '+batch.length+' · '+esc(f.name)+'</strong><progress value="0" max="100"></progress>'
   await new Promise((ok,fail)=>{
    const x=new XMLHttpRequest()
    x.open('PUT',url('upload',dest+'/'+relative));x.setRequestHeader('X-Space','1');x.setRequestHeader('X-Space-Language',SpaceLang.locale)
    x.upload.onprogress=e=>{if(e.total)box.lastElementChild.value=e.loaded*100/e.total}
    x.onload=()=>{if(x.status>=200&&x.status<300)return ok();let msg;try{msg=JSON.parse(x.responseText).error}catch{}fail(Error(msg||tr('Ошибка загрузки')))}
    x.onerror=()=>fail(Error(tr('Соединение прервано')));x.send(f)
   })
  }
  if(batch.length===1&&me?.username===user)Inbox.uploaded(dest+'/'+(batch[0].relative||batch[0].name))
  else toast(tr('Файлы загружены'))
 }catch(e){toast(e.message)}finally{box.hidden=true;uploading=false;if(me&&!dlg.open)action('refresh').catch(showError)}
}
document.addEventListener('click',e=>{
 const b=e.target.closest('[data-do]')
 if(b){e.preventDefault();action(b.dataset.do).catch(showError)}
})
document.ondragover=e=>{e.preventDefault();$('.drop')?.classList.add('over')}
document.ondragleave=e=>{if(!e.relatedTarget)$('.drop')?.classList.remove('over')}
document.ondrop=async e=>{
 e.preventDefault();$('.drop')?.classList.remove('over')
 if(!me||dlg.open||DiskSearch.active())return
 dropping++
 try{await Explorer.drop(e.dataTransfer)}catch(error){showError(error)}finally{dropping--}
}
dlg.addEventListener('click',e=>{if(e.target.closest('a[href="#backups"]'))dlg.close()})
window.onhashchange=()=>{dlg.close();render()}
if(SpaceLang.desktop)window.veldiskBusy=()=>uploading||dropping>0||restoring||BackupUI.restoring()
window.onbeforeunload=e=>{if(uploading||restoring){e.preventDefault();e.returnValue=''}}
window.addEventListener('space-language-change',e=>{
 if(uploading||dropping||restoring||BackupUI.restoring()){e.preventDefault();toast(uploading||dropping?tr('Дождитесь завершения загрузки.'):tr('Дождитесь окончания восстановления.'))}
})
async function applyBrand(){
 const {cloud,logo:png}=await api('brand')
 if(typeof cloud!=='string'||!cloud)return
 const image=png?'data:image/png;base64,'+png:'/space/orbit.svg'
 logo='<a class="brand custom-brand" href="#files" title="'+esc(cloud)+'"><img src="'+esc(image)+'" width="40" height="40" alt=""><span>'+esc(cloud)+'</span></a>'
 document.title=cloud
 const current=root.querySelector('.top>.brand,.auth>header>.brand')
 if(current)current.outerHTML=logo
}
applyBrand().catch(()=>{})
async function start(){
 if(!location.hash.startsWith('#join='))try{me=await api('profile')}catch{}
 await render(await DesktopSession?.resume())
}
start()

async function changes(){
 let cursor='',dirty=false
 let nextPeopleRefresh=Date.now()+60000,lastInbox=0
 const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms))
 for(;;){
  if(!me||document.hidden||!$('#rows')){await delay(2000);continue}
  try{
   if(dirty){
    if(dlg.open||uploading||restoring||Explorer.selecting()||$('.find input')?.value){await delay(1200);continue}
    const version=seq, next=await api('profile')
    if(version!==seq||dlg.open||uploading||Explorer.selecting()||!me||$('.find input')?.value)continue
    me=next
    const scroll=window.scrollY
    if(mode==='files'&&path&&me.folders.some(f=>f.name===path.split('/')[1]&&writable===(f.role==='write'))){
     const result=await api('files?path='+encodeURIComponent(path))
     if(version!==seq||dlg.open||uploading||!me||$('.find input')?.value)continue
     if(Explorer.selecting())continue
     items=result.items;rows()
     const meterBox=$('.rail-foot')
     if(meterBox)meterBox.outerHTML=storagePanel()
    }else{
     await render();window.scrollTo(0,scroll)
    }
    dirty=false
   }
   if(mode==='people'&&me?.owner&&Date.now()>=nextPeopleRefresh&&!dlg.open&&!$('.find input')?.value){
    nextPeopleRefresh=Date.now()+60000
    const version=seq,next=await api('people')
    if(version===seq&&mode==='people'&&me?.owner&&!dlg.open&&!$('.find input')?.value&&$('.client-bar')&&
       !document.activeElement?.closest('.client-bar,#rows')&&JSON.stringify(info)!==JSON.stringify(next)){
     const opened=openDevices(),active=updateFilter()
     info=next
     $('.client-bar').outerHTML=clientBar(active)
     rows(opened)
    }
   }
   const data=await api('events?since='+encodeURIComponent(cursor))
   dirty=!!cursor&&data.revision!==cursor;cursor=data.revision
   if(!dirty||Date.now()-lastInbox>=5000){Inbox.refresh(dirty);lastInbox=Date.now()}
   if(dirty)await delay(780)
  }catch{await delay(10000)}
 }
}
changes()
