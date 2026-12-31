'use strict'
const $=s=>document.querySelector(s),root=$('#root'),dlg=$('dialog'),base='/_space/api/'
const esc=v=>String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]))
const icon=i=>'<svg class="icon" aria-hidden="true"><use href="/space/icons.svg#'+i+'"></use></svg>'
const act=(cmd,i,title,style='')=>'<button type="button" class="'+(style||'square')+'" data-do="'+esc(cmd)+'" title="'+esc(title)+'" aria-label="'+esc(title)+'">'+icon(i)+(style?esc(title):'')+'</button>'
const logo='<a class="brand" href="#files"><img src="/space/orbit.svg" width="40" height="40" alt="">Space</a>'
const windows='<a class="windows" download href="/space/Space.exe"><svg width="16" height="16" viewBox="0 0 17 17" fill="currentColor"><path d="M0 1.8 7 1v7H0zm8-.94L17 0v8H8zM0 9h7v7l-7-.8zm8 0h9v8l-9-.9z"/></svg> Скачать для Windows</a>'
const date=t=>t?new Date(t).toLocaleDateString('ru',{day:'numeric',month:'short',year:'numeric'}):'Бессрочно'
function size(n){let i=0;while(n>=1024&&i<4){i++;n/=1024}return n.toLocaleString('ru',{maximumFractionDigits:1})+' '+['Б','КБ','МБ','ГБ','ТБ'][i]}
const role=r=>r==='write'?'Редактор':'Читатель'
const notice=s=>'<p class="muted">'+esc(s)+'</p>'
const submit=s=>'<p role="alert"></p><button class="primary" type="submit">'+s+'</button>'
let me,info,links,items=[],seq=0,mode,path='',writable=false,timer,uploading=false
let logbook,restoring=false,partialLinks=false
const inLog=()=>mode==='history'||mode==='trash'
const screens={files:'Мой диск',spaces:'Пространства',people:'Участники',links:'Ссылки',history:'История',trash:'Корзина'}
const url=(op,p)=>base+op+'?path='+encodeURIComponent(p)
const folderLink=p=>'#files'+p.split('/').map(encodeURIComponent).join('/')
function theme(t){document.documentElement.dataset.theme=t;localStorage.theme=t;document.querySelectorAll('[data-do=theme]').forEach(x=>x.innerHTML=icon(t==='dark'?'sun':'moon'))}
theme(localStorage.theme||'dark')
const toggle=()=>act('theme',localStorage.theme==='dark'?'sun':'moon','Сменить тему')
fetch('/space/Space.exe',{method:'HEAD'}).then(r=>document.body.classList.toggle('noexe',!r.ok)).catch(()=>{})
function toast(text){const el=$('#toast');el.hidden=false;el.textContent=text;clearTimeout(timer);timer=setTimeout(()=>el.hidden=true,3400)}
async function api(name,payload,signal){
 const r=await fetch(base+name,payload?{method:'POST',headers:{'X-Space':'1','Content-Type':'application/json'},body:JSON.stringify(payload)}:{signal})
 const data=await r.json().catch(()=>({error:'Нет ответа от сервера'}))
 if(r.status===428&&name==='login')SpaceMFA.prompt($('.auth form'))
 if(r.status===401&&me&&name!=='login'){seq++;SpaceUI.reset();me=null;logbook=null;links=null;items=[];info=null;$('#working').hidden=true;dlg.close();auth()}
 if(!r.ok||data.error)throw Error(data.error||'Запрос не выполнен')
 return data
}
function showError(e){const a=$(dlg.open?'dialog [role=alert]':'#root [role=alert]');if(a)a.textContent=e.message;else toast(e.message)}
function modal(title,body,save,fn){
 dlg.innerHTML='<header><h2>'+esc(title)+'</h2>'+act('close','x','Закрыть')+'</header>'+(save?'<form>'+body+submit(save)+'</form>':body)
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
function auth(inv,error,existing=false){
 DiskSearch.reset()
 const workspace=!!inv?.workspaceId,token=location.hash.slice(6)
 const known=!!inv&&!!me&&!existing
 const join=!!inv&&!existing&&!known
 document.title=(inv?'Приглашение':'Вход')+' · Space'
 const loginFields='<label>Логин<input name="username" autocomplete="username" autocapitalize="off" spellcheck="false" maxlength="63" placeholder="'+(join?'Латинские буквы и цифры':'Ваш логин')+'" required></label>'+
 '<label>Пароль<span class="password"><input type="password" name="password" autocomplete="'+(join?'new':'current')+'-password" '+(join?'minlength="12" maxlength="128"':'')+' placeholder="'+(join?'От 12 символов':'Введите пароль')+'" required>'+act('reveal','eye','Показать пароль')+'</span></label>'
 const invitation=inv?'<p class="muted">'+(workspace?'Пространство':'Приглашение')+' «'+esc(inv.workspaceName||inv.label)+'»</p><div class="invited">'+(inv.folders||[]).map(f=>'<div>'+icon('folder')+esc(f.name)+'<small>'+role(f.role)+'</small></div>').join('')+'</div>'+(workspace?notice('Личная папка будет доступна только вам и владельцу диска.'):''):notice('Файлы и общие папки на любом устройстве.')
 const switchMode=inv?'<button type="button" class="back" id="switchLogin">'+(known?'Использовать другой аккаунт':existing?'Создать новый аккаунт':'У меня уже есть аккаунт')+'</button>':'<div class="divider">или</div>'+windows
 const label=known?(me.owner?'Открыть на диске':'Присоединиться как '+esc(me.username)):existing?'Войти и присоединиться':join?'Присоединиться':'Войти'
 root.innerHTML='<div class="auth"><section><header>'+logo+toggle()+'</header><article>'+
 (error?'<h1>Приглашение недоступно</h1>'+notice(error)+'<a href="#files" class="primary">Ко входу</a>':
 '<h1>'+(known?'Вас пригласили':join?'Создать аккаунт':'Войти в Space')+'</h1>'+invitation+
 '<form>'+(known?'':loginFields)+submit(label+icon('arrow-right'))+'</form>'+switchMode)+
 '</article><footer>'+icon('lock-keyhole')+esc(location.hostname)+'</footer></section><aside><canvas aria-hidden="true"></canvas></aside></div>'
 if(!inv&&!error&&matchMedia('(max-width:850px)').matches)$('.auth article').prepend($('.auth aside'))
 if($('canvas').getBoundingClientRect().width){
  const script=document.createElement('script');script.src='/space/planet.js';root.append(script)
 }
 if($('#switchLogin'))$('#switchLogin').onclick=()=>auth(inv,null,!existing)
 if(!error)bind($('form'),async d=>{
  if(!known){
   d.username=d.username.trim().toLowerCase()
   if(join)d.token=token
   me=await api(join?'join':'login',d)
  }
  if(inv&&!join&&!me.owner){
   await api(workspace?'workspace-accept':'shared-accept',{token})
   me=await api('profile')
  }
  const destination=inv?.folders?.length===1?folderLink('/'+inv.folders[0].name):'#files'
  history.replaceState(null,'','/space/'+(workspace?SpaceUI.link(inv.workspaceId):inv?destination:location.hash||'#files'))
  await render()
  if(inv&&me)modal('Диск готов',notice('Если Space уже подключён на этом ПК, папки появятся автоматически. Для первого подключения запустите Space.exe и подтвердите вход в браузере.')+SharedUI.connect()+windows+act('close','folder','Открыть в браузере','flat'))
 })
}
function shell(){
 const nav=(id,i)=>'<a '+(mode===id?'class="on" aria-current="page"':'')+' href="#'+id+'">'+icon(i)+'<span>'+screens[id]+'</span></a>'
 let used=me.folders.reduce((n,f)=>n+f.usedBytes,0)
 const menu=nav('files','hard-drive')+(me.owner||me.folders.some(f=>f.workspaceId)?nav('spaces','layout-grid'):'')+(me.owner?nav('people','users-round'):'')+nav('links','link-2')+(me.owner?nav('history','clock-3')+nav('trash','trash-2'):'')
 const hint=inLog()?'Поиск по пути или автору':mode==='spaces'?SpaceUI.hint():mode==='files'?'Поиск по всему диску':'Поиск'
 root.innerHTML='<div class="desk"><aside class="rail">'+logo+'<nav>'+menu+'</nav><div class="foot"><div class="meter">'+icon('cloud')+'Хранилище'+meter(used,me.capacityBytes)+'</div>'+SharedUI.connect('flat connect-drive')+windows+'</div></aside><section class="pane"><header class="top">'+logo+'<div class="find">'+icon('search')+'<input type="search" aria-label="Поиск" placeholder="'+hint+'"></div>'+act('refresh','refresh-cw','Обновить')+toggle()+'<button class="account" data-do="account"><b>'+esc(me.username[0].toUpperCase())+'</b><span>'+esc(me.username)+'</span>'+icon('chevron-down')+'</button></header><div id="view"></div></section></div>'
}
function meter(n,total){return '<progress max="'+total+'" value="'+n+'"></progress><small>'+size(n)+' из '+size(total)+'</small>'}
function title(name,actions=''){return '<div class="pagehead"><h1>'+name+'</h1><div class="actions">'+actions+'</div></div>'}
function empty(i,h,txt){return '<div class="empty">'+icon(i)+'<h3>'+esc(h)+'</h3>'+notice(txt)+'</div>'}
const folder='<svg class="folder" viewBox="0 0 74 58"><path d="M2 9Q2 3 8 3H25Q28 3 31 6L36 11H66Q72 11 72 17V49Q72 55 66 55H8Q2 55 2 49Z" fill="#3774e7"/><rect x="7" y="13" width="60" height="30" rx="4" fill="#ceeaff"/><path d="M1 22Q1 16 7 16H67Q73 16 73 22L71 50Q70 56 65 56H9Q4 56 3 50Z" fill="url(#fold)" stroke="#82c7ff" stroke-width=".7"/></svg>'
function disk(){
 let place=''
 const trail=SpaceUI.trail()||'<a href="#files">Мой диск</a>'+path.split('/').slice(1).map(s=>{place+='/'+s;return icon('chevron-right')+'<a href="'+folderLink(place)+'">'+esc(s)+'</a>'}).join('')
 const actions=path?(writable?act('mkdir','folder-plus','Папка','outline')+act('upload','upload','Загрузить','primary'):'<small>Только чтение</small>'):act('sh-create','folder-plus','Общая папка','outline')+(me.owner?act('invite','user-plus','Пригласить','primary'):'')
 $('#view').innerHTML=title(trail,actions)+'<input type="file" id="pick" multiple hidden><div id="rows"></div>'
 $('#pick').onchange=e=>upload([...e.target.files])
 if(path&&writable)$('#view').classList.add('drop')
}
const pic=s=>/\.(jpe?g|png|webp|gif)$/i.test(s)
function fileicon(f){return icon(f.dir?'folder':pic(f.name)?'image':/\.(zip|7z|rar)$/i.test(f.name)?'file-archive':/\.(mp4|mov|avi)$/i.test(f.name)?'film':/\.(wav|mp3)$/i.test(f.name)?'music':'file-text')}
function memberPills(fs){return SpaceUI.pills(fs).map(f=>'<span class="pill">'+esc(f.name)+(f.workspace?icon('layout-grid'):f.role==='read'?icon('eye'):'')+'</span>').join('')}
const seenAt=new Intl.DateTimeFormat('ru-RU',{dateStyle:'short',timeStyle:'short'})
function needsUpdate(client){
 const valid=v=>/^\d+\.\d+\.\d+$/.test(v)
 if(!valid(info.currentVersion)||!valid(client.version))return false
 const current=info.currentVersion.split('.').map(Number),installed=client.version.split('.').map(Number)
 for(let i=0;i<3;i++)if(current[i]!==installed[i])return current[i]>installed[i]
 return false
}
const hasUpdate=m=>m.clients?.some(needsUpdate)
const needsHelp=c=>c.updateState==='failed'||(c.updateState==='manual'&&needsUpdate(c))
const updateFilter=()=>document.querySelector('.client-bar .update-filter[aria-pressed=true]')?.dataset.do||''
function updateLabel(c){
 const states={manual:'Обновление вручную',checking:'Идёт проверка',downloading:'Скачивается обновление',
  ready:'Готово к установке',transfer:'Ждёт окончания передачи',files:'Ждёт закрытия файлов',
  deferred:'Установка отложена',failed:'Сбой обновления · повтор через 30 минут',trial:'Проверяется запуск'}
 if(c.updateState==='idle'&&needsUpdate(c))return 'Ожидает проверки'
 return Object.hasOwn(states,c.updateState)?states[c.updateState]:''
}
const updateHelp=()=>act('updateHelp','info','Как обновить Space','update-help')
function clientBar(filtered){
 const clients=info.members.flatMap(m=>m.clients||[])
 const current=clients.filter(c=>c.version===info.currentVersion).length
 const filter=(key,label,count)=>count?'<button type="button" class="update-filter" data-do="'+key+'" aria-pressed="'+(filtered===key)+'">'+label+' · '+count+'</button>':''
 const progress=clients.length&&info.currentVersion?' · '+current+' из '+clients.length+' ПК':''
 return '<div class="client-bar"><span title="Установки за последние 30 дней">'+icon('monitor')+'Space '+esc(info.currentVersion)+progress+'</span>'+
  filter('updates','Есть обновление',clients.filter(needsUpdate).length)+
  filter('attention','Требуют внимания',clients.filter(needsHelp).length)+updateHelp()+'</div>'
}
function devices(clients){
 if(!clients?.length)return '<small class="devices">Нет данных о версии</small>'
 function client(c){
  const date=new Date(c.lastSeen),known=c.lastSeen>0&&Number.isFinite(date.getTime())
  const seen=known?'<time datetime="'+date.toISOString()+'" title="Последнее подключение" aria-label="Последнее подключение '+seenAt.format(date)+'">'+icon('clock-3')+seenAt.format(date)+'</time>':''
  const detail=updateLabel(c)
  const state=detail?'<span class="update-state'+(needsHelp(c)?' attention':'')+'">'+esc(detail)+'</span>':''
  return '<span class="device"><span class="version'+(needsUpdate(c)?' outdated':'')+'">'+icon('monitor')+esc(c.version)+'</span>'+state+seen+'</span>'
 }
 const ordered=[...clients].sort((a,b)=>Number(needsHelp(b))-Number(needsHelp(a))||Number(needsUpdate(b))-Number(needsUpdate(a)))
 const first=client(ordered[0])
 if(clients.length===1)return '<div class="devices">'+first+'</div>'
 return '<details class="devices"><summary>'+first+'<span class="more-devices">Ещё '+(clients.length-1)+icon('chevron-down')+'</span></summary>'+ordered.slice(1).map(client).join('')+'</details>'
}
function memberRow(m,i){
 const update=hasUpdate(m)?'<span class="outdated">Есть обновление</span>':''
 return '<div class="row member" data-member="'+esc(m.username)+'"><b>'+esc(m.username[0].toUpperCase())+'</b><div class="grow"><div class="member-title"><strong>'+esc(m.username)+'</strong>'+update+'</div>'+devices(m.clients)+'</div><div class="tags">'+(m.owner?'Владелец':memberPills(m.folders))+'</div>'+(m.owner?'':act('access:'+i,'settings','Настроить доступ'))+'</div>'
}
const actions={snapshot:'Резервная копия',delete:'Удаление',replace:'Изменение',create:'Загрузка',mkdir:'Новая папка',move:'Перемещение',copy:'Копирование',restore:'Восстановление'}
const filename=p=>p.split('/').pop()
const clock=new Intl.DateTimeFormat('ru-RU',{hour:'2-digit',minute:'2-digit'})
function logView(data,filtered){
 const trash=mode==='trash'
 const capacity=data.limitBytes>0?'<div class="quota">Корзина и версии'+meter(data.usedBytes,data.limitBytes)+'</div>':''
 const description=trash?'Восстановите файл или папку вместе со всем содержимым.':'Здесь видны действия всех участников диска.'
 const filter=trash?'':'<button type="button" class="update-filter" aria-pressed="'+filtered+'" data-do="versions">'+icon('refresh-cw')+'Можно восстановить</button>'
 return title(screens[mode],capacity)+'<div class="log-bar">'+notice(description+' Срок хранения удалённых файлов и версий — '+data.days+' дн.')+filter+'</div><div id="rows"></div>'
}
function logRows(ok,q){
 const trash=mode==='trash',filtered=$('[data-do=versions]')?.getAttribute('aria-pressed')==='true'
 const now=new Date(),yesterday=new Date()
 yesterday.setDate(now.getDate()-1)
 let html='',group=''
 for(const [i,x] of logbook.items.entries()){
  const action=actions[x.action]||'Изменение'
  if(filtered&&!x.canRestore||!ok([x.path,x.to,x.username,action].join(' ')))continue
  const when=new Date(x.at),day=when.toDateString(),to=x.to&&x.to!==x.path?x.to:''
  if(group!==day){
   group=day
   html+='<h3 class="day">'+(day===now.toDateString()?'Сегодня':day===yesterday.toDateString()?'Вчера':date(x.at))+'</h3>'
  }
  const name=filename(to||x.path)
  const where=to?x.path+' → '+to:x.path.slice(0,x.path.lastIndexOf('/'))||'/'
  const meta=[action,x.username]
  if(x.canRestore&&!x.dir&&Number.isFinite(x.size))meta.push(size(x.size))
  if(x.canRestore&&x.expiresAt)meta.push('Хранится до '+date(x.expiresAt))
  const buttons=x.canRestore?'<div class="log-actions">'+act('restore:'+i,'refresh-cw','Восстановить','recover')+act('purge:'+i,'trash-2','Удалить навсегда')+'</div>':''
  html+='<div class="row log-row"><time datetime="'+when.toISOString()+'" title="'+seenAt.format(when)+'">'+clock.format(when)+'</time><b>'+fileicon({name,dir:x.dir})+'</b>'+
   '<div class="grow"><strong>'+esc(name)+'</strong><small class="where" title="'+esc(where)+'">'+esc(where)+'</small><small>'+esc(meta.filter(Boolean).join(' · '))+'</small></div>'+buttons+'</div>'
 }
 if(!html){
  if(q||filtered)html=empty('search','Ничего не найдено',logbook.next?'Проверьте более ранние записи.':'Измените запрос или сбросьте фильтр.')
  else html=trash?empty('trash-2','Корзина пуста','Сюда попадут файлы и папки, удалённые участниками.'):empty('clock-3','Изменений пока нет','Здесь появятся записи о работе с файлами.')
 }
 return html+(logbook.next?act('earlier','chevron-down','Показать более ранние записи','outline earlier'):'')
}
async function earlier(){
 const version=seq,button=$('[data-do=earlier]'),book=logbook
 if(!button||book.loading||!book.next)return
 book.loading=true;button.disabled=true
 try{
  const data=await api(mode+'?before='+encodeURIComponent(logbook.next))
  if(version!==seq||!me)return
  logbook.items.push(...(data.items||[]));logbook.next=data.next;rows()
 }finally{book.loading=false;button.disabled=false}
}
function restoreEntry(x){
 const target=x.to||x.path,name=filename(target),previous=x.action==='replace'||!!x.to
 modal(previous?'Вернуть предыдущую версию?':x.dir?'Восстановить папку?':'Восстановить файл?',
  notice(target)+notice('Если это имя уже занято, Space сохранит отдельную копию. Содержимое увидят все, кому доступна папка.'),'Восстановить',async()=>{
   if(restoring)throw Error('Дождитесь окончания восстановления.')
   const box=$('#working'),owner=me.username
   restoring=true
   box.innerHTML=icon('refresh-cw')+'<span>Восстанавливаем '+esc(name)+'</span>'
   box.hidden=false;dlg.close()
   try{
    const result=await api('restore',{id:x.id})
    if(me?.username!==owner)return
    if(!dlg.open&&!uploading&&inLog())await render()
    toast('Восстановлено · '+result.path)
   }catch(e){if(me?.username===owner)toast(e.message)}
   finally{box.hidden=true;box.replaceChildren();restoring=false}
  })
}
function linkRows(ok,q){
 let privateRows='',externalRows=''
 for(const [i,s] of links.entries()){
  if(!ok([s.path,s.name,s.creator].join(' ')))continue
  const expired=s.expiresAt>0&&s.expiresAt<=Date.now()
  const details=[s.creator,s.pending?'Идёт загрузка':'',s.protected?'С паролем':'',expired?'Срок истёк':s.expiresAt?'До '+date(s.expiresAt):'Без срока']
  const html='<div class="row share-row"><b>'+icon(s.pending?'cloud-upload':'link-2')+'</b><div class="grow"><strong>'+esc(s.name||filename(s.path))+'</strong><small>'+esc(s.path)+'</small><small>'+esc(details.filter(Boolean).join(' · '))+'</small></div>'+
   (expired?'':act('copy:'+i,'copy','Скопировать ссылку'))+act('unshare:'+i,'link-2-off','Закрыть ссылку')+'</div>'
  if(s.public)externalRows+=html
  else privateRows+=html
 }
 const list=(privateRows?'<h3>Для участников с доступом к папке</h3>'+privateRows:'')+(externalRows?'<h3>Без входа в Space</h3>'+externalRows:'')
 if(!links.length&&partialLinks)return notice('В доступном разделе ссылок пока нет.')
 if(!links.length&&!q)return empty('link-2','Ссылок пока нет','Нажмите на значок ссылки рядом с файлом, чтобы поделиться им.')
 return list
}
const openDevices=()=>new Set(Array.from(document.querySelectorAll('details.devices[open]'),el=>el.closest('.member').dataset.member))
function rows(opened=openDevices()){
 const q=$('.find input').value.trim().toLocaleLowerCase()
 const ok=s=>s.toLocaleLowerCase().includes(q)
 let html=''
 if(mode==='files'&&!path){
  html='<svg width="0" height="0" style="position:absolute"><defs><linearGradient id="fold" x2="0" y2="1"><stop stop-color="#7ac6ff"/><stop offset="1" stop-color="#3983f3"/></linearGradient></defs></svg>'
  const cards=me.folders.filter(f=>!f.workspaceId&&ok(f.name)).map(f=>'<article class="card"><a href="'+folderLink('/'+f.name)+'">'+folder+'<h3>'+esc(f.name)+'</h3>'+meter(f.usedBytes,f.quotaBytes)+'</a>'+act('sh-menu:'+me.folders.indexOf(f),f.role==='read'?'eye':'ellipsis','Действия с папкой «'+f.name+'»')+'</article>').join('')
  html+=cards?'<div class="cards">'+cards+'</div>':''
  if(!cards)html=''
  html+=SpaceUI.rootCards(ok,q)
 }else if(mode==='spaces'){
  html=SpaceUI.rows(ok,q)
 }else if(mode==='files'){
  for(const [i,f] of items.entries())if(ok(f.name)){
   const p=path+'/'+f.name
   html+='<div class="row"><a class="entry" '+(f.dir?'href="'+folderLink(p)+'"':pic(f.name)?'href="'+url('download',p)+'" data-do="preview:'+i+'"':'href="'+url('download',p)+'"')+'>'+fileicon(f)+'<span>'+esc(f.name)+'</span></a><small class="date">'+date(f.modified)+'</small><small>'+(f.dir?'':size(f.size))+'</small>'+SpaceUI.publishButton(f,i)+act((f.dir?'sh-linkitem:':'share:')+i,'link-2','Поделиться')+(writable||!f.dir?act('more:'+i,'ellipsis','Действия'):'')+'</div>'
  }
  if(!items.length&&!q)html=empty(writable?'cloud-upload':'folder-open','В папке пока пусто',writable?'Перетащите файлы сюда или нажмите «Загрузить».':'Здесь появятся файлы от участников.')
 }else if(mode==='people'){
  const invites=info.invites.map((v,i)=>v.workspaceId||!ok(v.label)?'':'<div class="row"><b>'+icon('link-2')+'</b><div class="grow"><strong>'+esc(v.label)+'</strong><small>'+(v.expiresAt<=Date.now()?'Истекло':v.used===v.limit?'Мест нет':'До '+date(v.expiresAt))+' · '+v.used+' из '+v.limit+'</small></div><div class="tags">'+memberPills(me.folders.filter(f=>v.grants?.[f.id]).map(f=>({...f,role:v.grants[f.id]})))+'</div>'+act('revoke:'+i,'link-2-off','Закрыть приглашение')+'</div>').join('')
  const filtered=updateFilter()
  if(invites&&!filtered)html+='<h3>Приглашения</h3>'+invites
  const users=info.members.map((m,i)=>ok(m.username)&&(!filtered||(filtered==='attention'?m.clients?.some(needsHelp):hasUpdate(m)))?memberRow(m,i):'').filter(Boolean)
  if(users.length)html+='<h3>На диске · '+users.length+(users.length<info.members.length?' из '+info.members.length:'')+'</h3>'+users.join('')
 }else html=inLog()?logRows(ok,q):linkRows(ok,q)
 $('#rows').innerHTML=html||empty('search','Ничего не найдено','Попробуйте другое название.')
 if(opened.size)document.querySelectorAll('details.devices').forEach(el=>{el.open=opened.has(el.closest('.member').dataset.member)})
}
async function render(){
 DiskSearch.reset()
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
 const shortcut=SharedUI.shortcut(hash)
 const selectedFile=shortcut&&['browse-file','share-file'].includes(shortcut.action)
 if(shortcut){
  hash=shortcut.action==='file-history'&&me.owner?'history':'files'
  if(selectedFile)hash=folderLink(shortcut.path.slice(0,shortcut.path.lastIndexOf('/'))).slice(1)
  history.replaceState(null,'','/space/#'+hash)
 }
 const reloading=mode===hash&&inLog()
 const versions=reloading&&$('[data-do=versions]')?.getAttribute('aria-pressed')==='true'
 const query=shortcut?.action==='file-history'?shortcut.path:reloading?$('.find input')?.value:''
 mode=SpaceUI.route(hash)?'spaces':hash==='links'||me.owner&&['people','history','trash'].includes(hash)?hash:'files'
 try{path=hash.startsWith('files/')?decodeURIComponent(hash.slice(5)):''}catch{path=''}
 const f=me.folders.find(f=>f.name===path.split('/')[1])
 writable=f?.role==='write'
 document.title=(path.split('/').pop()||screens[mode])+' · Space'
 const filtered=updateFilter()
 const expanded=openDevices()
 shell()
 const v=$('#view')
 v.innerHTML='<div class="loading">Загрузка…</div>'
 try{
  if(mode==='files'){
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
   info=data;v.innerHTML=title('Участники',HealthUI.button()+GroupsUI.buttons()+act('invite','user-plus','Пригласить','primary'))+clientBar(filtered)+'<div id="rows"></div>'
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
   const warning=partialLinks?'<div role="alert">Не удалось загрузить '+(quick.status==='rejected'?'ссылки для участников':'ссылки без входа')+'. Обновите список.</div>':''
   v.innerHTML=title('Ссылки')+notice('Ссылками Space Drop можно управлять через значок Space рядом с часами в Windows.')+warning+'<div id="rows"></div>'
  }
  $('.find input').oninput=()=>rows();rows(expanded)
  if(mode==='files')DiskSearch.bind()
  if(selectedFile){
   const index=items.findIndex(f=>!f.dir&&path+'/'+f.name===shortcut.path)
   if(index<0)modal('Файл недоступен',notice('Проверьте, завершена ли отправка и есть ли у вас доступ к файлу.'))
   else if(shortcut.action==='share-file')await action('share:'+index)
   else{
    const target=$('[data-do="share:'+index+'"]')?.closest('.row')
    if(target){target.scrollIntoView({block:'center'});target.style.background='rgba(75,132,244,.16)';target.querySelector('.entry')?.focus()}
   }
  }else if(shortcut&&hash==='files')await SharedUI.dispatch(shortcut)
 }catch(e){if(id===seq)v.innerHTML=empty('circle-alert',e.message,'')+act('refresh','refresh-cw','Повторить','outline')}
}
function grants(defaults){
 return '<h3>Доступ к папкам</h3>'+me.folders.map((f,i)=>f.workspaceId?'':'<label class="permission">'+icon('folder')+'<span>'+esc(f.name)+'</span><select name="folder'+i+'">'+[['','Нет доступа'],['read','Читатель'],['write','Редактор']].map(([key,v])=>'<option value="'+key+'" '+(defaults[f.id]===key?'selected':'')+'>'+v+'</option>').join('')+'</select></label>').join('')+notice('Читатель может смотреть и скачивать. Редактор может также добавлять, менять и удалять файлы.')
}
function choices(d){return Object.fromEntries(me.folders.map((f,i)=>[f.id,!f.workspaceId&&d['folder'+i]]).filter(x=>x[1]))}
const duration='<label>Срок, дней<input type="number" min="1" max="30" name="days" value="7" required></label>'
async function copy(s){await navigator.clipboard.writeText(s)
 if(dlg.open&&$('dialog [data-do=clipboard]'))$('dialog [data-do=clipboard]').innerHTML=icon('check')+'Скопировано'
 else toast('Ссылка скопирована')}
function present(link,once,internal=false,description=""){
 modal('Ссылка готова',notice(description|| (once?'Скопируйте её сейчас. Позже можно будет только закрыть приглашение.':internal?'Чтобы открыть ссылку, получателю нужно войти в Space и иметь доступ к этой папке.':'По ссылке можно открывать и скачивать файлы.'))+'<input readonly aria-label="Ссылка" value="'+esc(link)+'">'+act('clipboard','copy','Скопировать ссылку','primary'))
 $('dialog input').select()
 copy(link).catch(()=>{})
}
function invite(){
 modal('Пригласить на диск','<label>Название приглашения<input name="label" maxlength="100" required value="Команда"></label><div class="pair"><label>Мест<input type="number" name="limit" min="1" max="1000" required value="40"></label>'+duration+'</div>'+grants({common:'write'}),'Создать ссылку',async d=>{
  const g=choices(d);if(!Object.keys(g).length)throw Error('Выберите хотя бы одну папку.')
  const r=await api('invite',{label:d.label,days:+d.days,limit:+d.limit,grants:g})
  present(location.origin+'/space/#join='+r.token,true)
  if(mode==='people')await render()
 })
}
async function done(op,data){await api(op,data);dlg.close();await render()}
function confirmAct(title,body,save,op,d){modal(title,notice(body),save,()=>done(op,d));$('dialog [type=submit]').classList.add('danger')}
function nameModal(f){
 modal(f?'Переименовать':'Новая папка','<label>Название<input name="name" required maxlength="240" value="'+esc(f?.name)+'"></label>',f?'Сохранить':'Создать',d=>{
  let s=d.name.trim()
  if(!s||s==='.'||s==='..'||/[\\/:*?"<>|]/.test(s))throw Error('Укажите допустимое имя.')
  const p=path+'/'+s
  return f?done('move',{path:path+'/'+f.name,to:p}):done('mkdir',{path:p})
 })
 $('dialog input').select()
}
async function action(command){
 const [op,n]=command.split(':'),f=items[n],p=path+'/'+f?.name
 if(op.startsWith('ws-'))return SpaceUI.action(op,n)
 if(op.startsWith('grp-'))return GroupsUI.action(op,n)
 if(op.startsWith('sh-'))return SharedUI.action(op,n)
 switch(op){
 case 'reveal':{const i=$('[name=password]');i.type=i.type==='password'?'text':'password';$('.password button').innerHTML=icon(i.type==='password'?'eye':'eye-off');break}
 case 'theme':theme(localStorage.theme==='dark'?'light':'dark');break
 case 'refresh':if(DiskSearch.refresh())break;me=await api('profile');await render();break
 case 'close':dlg.close();break
 case 'mfa':await SpaceMFA.settings();break
 case 'health':await HealthUI.open();break
 case 'account':modal(me.username,notice((me.owner?'Владелец':'Участник')+' · '+location.hostname)+SharedUI.connect()+act('mfa','lock-keyhole','Двухфакторная защита','flat')+(me.owner?HealthUI.button():'')+windows+'<a class="flat" href="/space/connect.html">'+icon('monitor')+'Устройства</a>'+updateHelp()+act('logout','log-out','Выйти из аккаунта','flat'));break
 case 'attention':
 case 'updates':{
  const active=updateFilter()
  document.querySelectorAll('.client-bar .update-filter').forEach(button=>button.setAttribute('aria-pressed',String(active!==op&&button.dataset.do===op)))
  rows(openDevices());break
 }
 case 'updateHelp':
  modal('Как обновить Space',notice('В меню Space рядом с часами выберите «Проверить обновления». Для установки закройте файлы на диске и дождитесь завершения передач.')+
   notice('При сбое Space повторит проверку через 30 минут. Причина ожидания видна для клиентов с версии 0.12.0, которые выходили на связь в последние 10 минут.')+
   notice('Для версий до 0.5.0 и клиентов без автообновления установите новую версию вручную.')+
   '<ol class="update-steps"><li>Закройте открытые файлы и дождитесь, пока Space отправит все изменения.</li><li>Нажмите правой кнопкой на значок Space рядом с часами и выберите «Отключить и выйти».</li><li>Скачайте и запустите новую версию Space.exe.</li></ol>'+windows+
   (document.body.classList.contains('noexe')?notice('Скачать Space.exe с этого сервера пока нельзя. Попросите файл у владельца диска.'):'')+
   notice('Старые клиенты не передают номер версии. Если вы пользуетесь только браузером, обновлять ничего не нужно.'));break
 case 'logout':await api('logout',{});seq++;SpaceUI.reset();me=null;info=null;links=null;logbook=null;items=[];$('#working').hidden=true;dlg.close();history.replaceState(null,'','/space/');auth();break
 case 'invite':invite();break
 case 'access':{
  const m=info.members[n]
  const joined=m.folders.filter(f=>f.workspaceId)
  modal('Доступ · '+m.username,GroupsUI.personal(m)+SpaceUI.memberships(joined)+act('sh-permit:'+n,'folder-plus','Создание общих папок · '+(m.sharedGiB?m.sharedGiB+' ГиБ':'выключено'),'flat')+act('remove:'+n,'user-round','Отключить участника','flat red'),'Сохранить',d=>{
   const g=choices(d)
   if(!Object.keys(g).length&&!joined.length&&!m.groups?.length)throw Error('Выберите папку или отключите участника.')
   return done('member',{username:m.username,grants:g,groupRev:m.groupRev||''})
  });break
 }
 case 'remove':confirmAct('Отключить участника?',info.members[n].username+' потеряет доступ ко всем папкам. Этот логин останется занят.','Отключить','member',{username:info.members[n].username,grants:{},disable:true});break
 case 'revoke':confirmAct('Закрыть приглашение?',info.invites[n].label+' · Уже подключённые участники сохранят доступ.','Закрыть приглашение','revoke',{id:info.invites[n].id});break
 case 'upload':$('#pick').click();break
 case 'mkdir':nameModal();break
 case 'more':modal(f.name,(!f.dir?'<a class="flat" href="'+url('download',p)+'">'+icon('download')+'Скачать</a>':'')+SpaceUI.publishButton(f,n,true)+(me.owner&&f.dir?act('sh-dropitem:'+n,'inbox','Запросить файлы','flat'):'')+(writable?act('rename:'+n,'pencil','Переименовать','flat')+act('delete:'+n,'trash-2','Удалить','flat red'):''));break
 case 'preview':modal(f.name,'<img class="preview" alt="" src="'+url('preview',p)+'"><a class="flat" href="'+url('download',p)+'">'+icon('download')+'Скачать</a>');break
 case 'rename':nameModal(f);break
 case 'delete':confirmAct('Переместить в корзину?',f.name+(f.dir?' и всё содержимое папки':'')+' исчезнет у всех участников. Владелец диска сможет восстановить удалённое.','В корзину','delete',{path:p});break
 case 'versions':{
  const b=$('[data-do=versions]')
  b.setAttribute('aria-pressed',String(b.getAttribute('aria-pressed')!=='true'));rows();break
 }
 case 'earlier':await earlier();break
 case 'restore':restoreEntry(logbook.items[n]);break
 case 'purge':{
  const x=logbook.items[n]
  confirmAct('Удалить навсегда?',(x.to||x.path)+' · Эта копия исчезнет без возможности восстановления. Текущие файлы на диске останутся на месте.','Удалить навсегда','purge',{id:x.id});break
 }
 case 'sharefolder':
 case 'share':{
  const file=op==='share'?p:'/'+me.folders[n].name
  const folder=op==='sharefolder'||f.dir
  const audience=me.owner&&!folder?'<label>Доступ<select name="audience"><option value="members">Участники с доступом к папке</option><option value="anyone">Все, у кого есть ссылка</option></select></label>':''
  const extra=me.owner?'<div id="external"><label>Пароль для ссылки<input type="password" placeholder="Необязательно" name="password" autocomplete="new-password"></label>'+notice('Получатели смогут скачать содержимое без регистрации. Если зададите пароль, передайте его отдельно.')+'</div>':''
  modal('Поделиться',notice(file)+audience+duration+extra+'<p class="muted" id="internal">Ссылка откроется только у тех, кто вошёл в Space и уже имеет доступ к папке.</p>','Создать ссылку',async d=>{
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
 case 'unshare':confirmAct('Закрыть ссылку?',links[n].name+' · По этой ссылке больше нельзя будет скачать файлы.','Закрыть ссылку',links[n].quick?'quick-revoke':'unshare',{id:links[n].id});break
 }
}
async function upload(batch){
 if(!batch.length)return
 if(uploading)return toast('Дождитесь завершения загрузки.')
 if(!writable||mode!=='files'||!path)return toast('Сначала откройте папку с правом записи.')
 uploading=true
 const dest=path,box=$('#transfer')
 box.hidden=false
 try{
  for(const [i,f] of batch.entries()){
   box.innerHTML='<strong>'+(i+1)+' / '+batch.length+' · '+esc(f.name)+'</strong><progress value="0" max="100"></progress>'
   await new Promise((ok,fail)=>{
    const x=new XMLHttpRequest()
    x.open('PUT',url('upload',dest+'/'+f.name));x.setRequestHeader('X-Space','1')
    x.upload.onprogress=e=>{if(e.total)box.lastElementChild.value=e.loaded*100/e.total}
    x.onload=()=>{if(x.status>=200&&x.status<300)return ok();let msg;try{msg=JSON.parse(x.responseText).error}catch{}fail(Error(msg||'Ошибка загрузки'))}
    x.onerror=()=>fail(Error('Соединение прервано'));x.send(f)
   })
  }
  toast('Файлы загружены')
 }catch(e){toast(e.message)}finally{box.hidden=true;uploading=false;if(me&&!dlg.open)action('refresh').catch(showError)}
}
document.addEventListener('click',e=>{
 const b=e.target.closest('[data-do]')
 if(b){e.preventDefault();action(b.dataset.do).catch(showError)}
})
document.ondragover=e=>{e.preventDefault();$('.drop')?.classList.add('over')}
document.ondragleave=e=>{if(!e.relatedTarget)$('.drop')?.classList.remove('over')}
document.ondrop=e=>{e.preventDefault();$('.drop')?.classList.remove('over');if(me&&!dlg.open&&!DiskSearch.active())upload([...e.dataTransfer.files])}
window.onhashchange=()=>{dlg.close();render()}
window.onbeforeunload=e=>{if(uploading||restoring){e.preventDefault();e.returnValue=''}}
async function start(){
 if(!location.hash.startsWith('#join='))try{me=await api('profile')}catch{}
 await render()
}
start()

async function changes(){
 let cursor='',dirty=false
 let nextPeopleRefresh=Date.now()+60000
 const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms))
 for(;;){
  if(!me||document.hidden||!$('#rows')){await delay(2000);continue}
  try{
   if(dirty){
    if(dlg.open||uploading||restoring||$('.find input')?.value){await delay(1200);continue}
    const version=seq, next=await api('profile')
    if(version!==seq||dlg.open||uploading||!me||$('.find input')?.value)continue
    me=next
    const scroll=window.scrollY
    if(mode==='files'&&path&&me.folders.some(f=>f.name===path.split('/')[1]&&writable===(f.role==='write'))){
     const result=await api('files?path='+encodeURIComponent(path))
     if(version!==seq||dlg.open||uploading||!me||$('.find input')?.value)continue
     items=result.items;rows()
     const meterBox=$('.meter')
     if(meterBox)meterBox.innerHTML=icon('cloud')+'Хранилище'+meter(me.folders.reduce((n,f)=>n+f.usedBytes,0),me.capacityBytes)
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
   if(dirty)await delay(780)
  }catch{await delay(10000)}
 }
}
changes()
