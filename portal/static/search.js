'use strict'
// A search is scoped to the current signed-in view. No query or cursor is
// persisted in browser history, local storage or a shareable URL.
const DiskSearch=(()=>{
 let input,view,bar,results,local=false,job,wait
 const active=()=>!!(input?.isConnected&&mode==='files'&&input.value.trim()&&!local)
 function cancel(){
  clearTimeout(wait)
  job?.controller.abort()
  job=null
 }
 function reset(){
  cancel()
  input=view=bar=results=null
  local=false
 }
 function bind(){
  input=$('.find input');view=$('#view');results=$('#rows')
  input.maxLength=120
  input.autocomplete='off'
  input.setAttribute('aria-keyshortcuts','Control+k Meta+k')
  bar=document.createElement('div')
  bar.className='search-scope'
  bar.hidden=true
  bar.innerHTML='<div role="group" aria-label="'+tr('Область поиска')+'"><button type="button">'+icon('hard-drive')+tr('Весь диск')+'</button><button type="button">'+icon('folder')+(path?tr('Эта папка'):tr('В корне'))+'</button></div><button type="button" class="square" title="'+tr('Закрыть поиск')+'" aria-label="'+tr('Закрыть поиск')+'">'+icon('x')+'</button>'
  results.before(bar)
  const [all,here,clear]=bar.querySelectorAll('button')
  all.onclick=()=>{local=false;run(true)}
  here.onclick=()=>{local=true;run(true)}
  clear.onclick=()=>{input.value='';run();input.focus()}
  input.oninput=()=>run()
  input.onkeydown=e=>{
   if(e.key==='Escape'){e.preventDefault();clear.click()}
   if(e.key==='Enter'&&!e.isComposing){
    e.preventDefault()
    if(active()&&!job?.busy&&!job?.loaded)run(true)
    else results.querySelector('a')?.focus()
   }
  }
  if(input.value)run()
 }
 function run(now=false){
  cancel()
  const q=input.value.trim()
  if(!q)local=false
  bar.hidden=!q
  const [all,here]=bar.querySelectorAll('button')
  all.setAttribute('aria-pressed',String(!local))
  here.setAttribute('aria-pressed',String(local))
  input.placeholder=local?tr('Поиск в текущей папке'):tr('Поиск по всему диску')
  view.classList.toggle('global-search',active())
  view.classList.toggle('drop',!!path&&writable&&!active())
  if(!active())return rows()
  results.innerHTML=''
  if([...q].length<2||/[\/\\]/.test(q)){
   results.innerHTML=empty('search',tr('Уточните запрос'),tr('Введите хотя бы два символа из имени файла или папки без разделителей пути.'))
   return
  }
  const task=job={q,id:seq,controller:new AbortController(),found:new Set(),partial:false,cursor:''}
  results.innerHTML='<div class="search-hits"></div><div class="search-more" role="status"></div>'
  progress()
  wait=setTimeout(()=>more(task),now?0:340)
 }
 function progress(){
  results.querySelector('.search-more').innerHTML=icon('refresh-cw')+tr('Ищем в доступных папках…')
 }
 function current(task){
  return job===task&&task.id===seq&&active()&&me&&results.isConnected
 }
 async function more(task){
  if(!current(task)||task.busy)return
  task.busy=true
  progress()
  const area=results.querySelector('.search-hits'),footer=results.querySelector('.search-more')
  try{
   // Bound automatic traversal. Never keep scanning indefinitely just because
   // a tab was left open, even when the query matches nothing.
   for(let page=0;page<4;page++){
    const args=new URLSearchParams({q:task.q})
    if(task.cursor)args.set('cursor',task.cursor)
    const data=await api('search?'+args,undefined,task.controller.signal)
    if(!current(task))return
    const hits=data.items.filter(f=>!task.found.has(f.path))
    area.insertAdjacentHTML('beforeend',hits.map(f=>result(f,task.q)).join(''))
    for(const f of hits)task.found.add(f.path)
    task.cursor=data.cursor
    task.partial ||= data.partial
    if(hits.length||!task.cursor)break
   }
   task.loaded=true
   const n=task.found.size
   const note=task.partial?notice(tr('Часть папок не удалось проверить.')):''
   if(!task.cursor&&!n){
    footer.innerHTML=empty('search',tr('Совпадений нет'),tr('Попробуйте другую часть имени файла или папки.'))+note
    return
   }
   const count=notice(n?tr('Найдено ·')+' '+n:tr('Пока нет совпадений'))
   const capped=n>=1024
   footer.innerHTML=count+note+(!task.cursor?'':capped?notice(tr('Уточните запрос, чтобы сузить список.')):'<button type="button" class="outline">'+icon('chevron-down')+(n?tr('Показать ещё'):tr('Искать дальше'))+'</button>')
   const next=footer.querySelector('button')
   if(next)next.onclick=()=>more(task)
  }catch(err){
   if(!current(task)||err.name==='AbortError')return
   if(task.found.size)area.innerHTML=''
   footer.innerHTML=notice(err.message)+'<button class="outline">'+icon('refresh-cw')+tr('Повторить поиск')+'</button>'
   footer.querySelector('button').onclick=()=>run(true)
  }finally{task.busy=false}
 }
 function highlight(name,q){
  const at=name.toLowerCase().indexOf(q.toLowerCase())
  if(at<0)return esc(name)
  return esc(name.slice(0,at))+'<mark>'+esc(name.slice(at,at+q.length))+'</mark>'+esc(name.slice(at+q.length))
 }
 function result(f,q){
  const parent=f.path.slice(0,f.path.lastIndexOf('/'))
  const crumbs=parent.split('/').slice(1)
  const mount=me.folders.find(x=>x.name===crumbs[0]&&x.workspaceId)
  if(mount)crumbs.splice(0,1,mount.workspaceName,SpaceUI.folderName(mount))
  const where=crumbs.join(' / ')||tr('Мой диск')
  const destination=f.dir?folderLink(f.path):url('download',f.path)
  const label=f.dir?tr('Открыть папку'):tr('Скачать файл')
  return '<div class="row search-hit">'+fileicon(f)+'<div class="grow">'+
   '<a class="hit-name" href="'+destination+'" title="'+label+'">'+highlight(f.name,q)+'</a>'+
   '<a class="hit-path" href="'+folderLink(parent)+'" title="'+tr('Перейти в')+' '+esc(where)+'">'+esc(where)+'</a></div>'+
   '<small class="date">'+(f.modified?date(f.modified):'')+'</small><small>'+(f.dir?tr('Папка'):size(f.size))+'</small>'+
   '<a class="square" href="'+destination+'" title="'+label+'" aria-label="'+label+' '+esc(f.name)+'">'+icon(f.dir?'chevron-right':'download')+'</a></div>'
 }
 document.addEventListener('keydown',e=>{
  if((e.ctrlKey||e.metaKey)&&e.key.toLowerCase()==='k'&&input?.isConnected&&!dlg.open){
   e.preventDefault();input.focus();input.select()
  }
 })
 document.addEventListener('click',e=>{
  const a=e.target.closest('a')
  if(active()&&a&&a.hash&&a.hash===location.hash&&!e.ctrlKey&&!e.metaKey){input.value='';run()}
 })
 return {bind,reset,active,refresh(){if(!active())return false;run(true);return true}}
})()
