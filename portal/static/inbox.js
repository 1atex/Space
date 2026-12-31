'use strict'
const Inbox=(()=>{
 const title=()=>tr('Уведомления')
 const button=()=>act('notifications','inbox',title(),'flat')

 function row(item,seen){
  const fresh=item.id>seen
  const path=item.path||''
  const folder=item.kind===32&&path.startsWith('/')
  return '<li'+(fresh?' class="unread"':'')+'><strong>'+esc(item.title)+'</strong>'+
   '<small>'+esc(seenAt.format(new Date(item.at)))+'</small>'+
   (item.detail?notice(item.detail):'')+
   (path?'<p>'+esc(path)+'</p>':'')+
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
   box.innerHTML=read+latest+(items.length?'<ul>'+items.map(item=>row(item,page.seen)).join('')+'</ul>':notice(tr('Уведомлений пока нет')))+older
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
 return {button,open}
})()
