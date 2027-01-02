'use strict'
const Inbox=(()=>{
 const title=()=>tr('Уведомления')
 const button=()=>act('notifications','inbox',title(),'flat')

 const controls=()=>act('notice-prefs','settings',tr('Настроить уведомления'),'flat')
 const kinds=()=>[[64,tr('Файлы для меня')],[128,tr('Все новые файлы')],[32,tr('Готовность папок')],[1,tr('Изменения файлов и папок')],[2,tr('Участники и доступ')],[4,tr('Ошибки передачи')],[8,tr('Скачивания по ссылке')],[16,tr('Мало места в папке')]]
 let mark=0,login='',pending=false,last=0,unread=false
 function badge(count){
  unread=!!count
  const b=$('.top [data-do=notifications]')
  if(b)b.classList.toggle('has-news',unread)
 }
 async function refresh(force=false){
  if(!me||document.hidden||pending)return
  const user=me.username,first=user!==login
  if(first){mark=0;login=user;unread=false}
  badge(unread)
  if(!first&&!force&&Date.now()-last<45000)return
  pending=true;last=Date.now()
  try{
   const r=await fetch(base+'notifications',{headers:{'X-Space-Compact':'1','X-Space-File-After':String(mark),'X-Space-Language':SpaceLang.locale}})
   if(!r.ok||r.status===204)return
   const page=await r.json()
   if(me?.username!==user||login!==user)return
   badge(page.unread)
   const top=page.file||page.items?.[0]
   if(!first&&top&&top.id>Math.max(mark,page.seen||0)&&[64,128].includes(top.kind)&&!dlg.open&&$('#toast').hidden)
    toast(top.title+' · '+filename(top.path))
   if(top)mark=Math.max(top.id,mark)
  }catch{}finally{pending=false}
 }
 function reset(){login='';mark=0;last=0;unread=false}
 async function settings(){
  const user=me.username,page=await api('notifications')
  if(me?.username!==user)return
  const options=kinds().map(([bit,text])=>'<label class="inbox-check"><input type="checkbox" name="bit'+bit+'" '+((page.muted&bit)?'':'checked')+'>'+esc(text)+'</label>').join('')
  modal(tr('Настроить уведомления'),notice(tr('Для этого аккаунта на всех устройствах.'))+
   '<div class="inbox-quick">'+act('notice-all','bell',tr('Включить все'),'outline')+act('notice-none','x',tr('Отключить все'),'outline')+'</div>'+
   '<div class="inbox-options">'+options+'</div>',tr('Сохранить'),async values=>{
    const mask=kinds().reduce((n,[bit])=>values['bit'+bit]?n:n|bit,0)
    const result=await api('notifications',{action:'mute',mask:String(mask),filePrefs:true})
    badge(result.unread)
    await open()
   })
 }
 function selectAll(checked){dlg.querySelectorAll('.inbox-check input').forEach(el=>el.checked=checked)}
 function sendButton(n){return act('notice-file:'+n,'bell',tr('Уведомить о файле'),'flat')}
 async function send(p){
  const user=me.username
  modal(tr('Уведомить о файле'),'<div id="recipients">'+notice(tr('Загрузка…'))+'</div>')
  const host=$('#recipients')
  try{
   const {members}=await api('ready-people',{path:p})
   if(!host.isConnected||!dlg.open||me?.username!==user)return
   if(!members?.length){host.innerHTML=notice(tr('У других участников пока нет доступа к этой папке.'));return}
   const picker='<label>'+tr('Получатель')+'<select name="recipient" required><option value="">'+tr('Выберите участника')+'</option>'+members.map(u=>'<option value="'+esc(u)+'">'+esc(u)+'</option>').join('')+'</select></label>'
   modal(tr('Уведомить о файле'),'<div class="file-note">'+icon('file')+'<strong>'+esc(filename(p))+'</strong></div>'+
    notice(tr('Получатель увидит ваше имя и путь к файлу. Доступ к папке не изменится.'))+picker,tr('Отправить уведомление'),async data=>{
     const result=await api('notify-file',{path:p,recipient:data.recipient})
     dlg.close();toast(result.sent===false?tr('Уведомление уже отправлено'):tr('Уведомление отправлено'))
    })
   if(members.length===1)$('dialog [name=recipient]').value=members[0]
  }catch(e){if(host.isConnected)host.textContent=e.message}
 }
 function uploaded(p){
  toast(tr('Файлы загружены'))
  const user=me.username,el=$('#toast')
  const b=document.createElement('button')
  b.type='button';b.className='flat';b.textContent=tr('Уведомить о файле')
  b.onclick=()=>{el.hidden=true;if(me?.username===user)send(p).catch(showError)}
  el.append(b)
  clearTimeout(timer);timer=setTimeout(()=>{el.hidden=true;b.remove()},9000)
 }

 function row(item,seen){
  const fresh=item.id>seen
  const path=item.path||''
  const file=[64,128].includes(item.kind)&&path.startsWith('/')
  const folder=item.kind===32&&path.startsWith('/')
  return '<li'+(fresh?' class="unread"':'')+'><strong>'+esc(item.title)+'</strong>'+
   '<small>'+esc(seenAt.format(new Date(item.at)))+'</small>'+
   (item.detail?notice(item.detail):'')+
   (path?'<p>'+esc(path)+'</p>':'')+
   (file?'<a class="flat" href="#browse-file/'+encodeURIComponent(path.slice(1))+'">'+icon('folder-open')+tr('Показать в папке')+'</a>':'')+
   (item.kind===32&&item.title?.startsWith('Veldisk Delivery · ')?'<a class="flat" href="#delivery">'+icon('file-archive')+tr('Открыть Delivery')+'</a>':'')+
   (folder?'<a class="flat" href="'+esc(folderLink(path))+'">'+icon('folder-open')+tr('Открыть папку')+'</a>':'')+'</li>'
 }

 async function open(before=0,through=0){
  modal(title(),'<div class="inbox-list">'+notice(tr('Загрузка…'))+'</div>')
  const box=dlg.querySelector('.inbox-list')
  try{
   const page=await api('notifications'+(before?'?before='+before:''),through?{action:'read',through:String(through)}:null)
   if(!box.isConnected||!dlg.open)return
   const items=page.items||[]
   const read=!before&&page.unread&&items.length?'<button class="outline" type="button" data-read>'+tr('Отметить все прочитанными')+'</button>':''
   const latest=before?'<button class="flat" type="button" data-latest>'+tr('Последние')+'</button>':''
   const older=page.more&&items.length?'<button class="flat" type="button" data-older>'+tr('Ранее')+'</button>':''
   badge(page.unread)
   if(items.length)mark=Math.max(mark,items[0].id)
   box.innerHTML=controls()+read+latest+(items.length?'<ul>'+items.map(item=>row(item,page.seen)).join('')+'</ul>':notice(tr('Уведомлений пока нет')))+older
   dlg.scrollTop=0
   box.onclick=e=>{
    if(e.target.closest('[data-read]'))return open(0,items[0].id)
    if(e.target.closest('[data-latest]'))return open()
    if(e.target.closest('[data-older]'))return open(items[items.length-1].id)
    const link=e.target.closest('a')
    if(!link)return
    dlg.close()
    if(link.hash===location.hash)action('refresh').catch(showError)
   }
  }catch(e){
   if(box.isConnected&&dlg.open)box.textContent=e.message
  }
 }
 return {button,open,settings,selectAll,sendButton,send,uploaded,refresh,reset}
})()
