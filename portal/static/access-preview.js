'use strict'
window.AccessPreview=(()=>{
 function row(f,previous,editing,removed){
  const was=previous?.role||'',next=removed?'':f.role
  let change=''
  if(editing&&was!==next){
   change='<span class="access-from">'+esc(was?role(was):tr('Нет доступа'))+' → </span>'
  }
  const groups=f.groups?.length?tr('Через группы')+' · '+f.groups.join(', '):''
  const sources=groups?'<small>'+esc(groups+(f.inherited?' · '+role(f.inherited):''))+'</small>':''
  return '<li>'+icon('folder')+'<div><strong>'+esc(f.name)+'</strong>'+sources+'</div><span class="access-level">'+
   change+esc(next?role(next):tr('Нет доступа'))+'</span></li>'
 }
 function render({folders,before},editing){
  const prev=new Map((before||[]).map(f=>[f.id,f]))
  const next=new Map(folders.map(f=>[f.id,f]))
  const removed=(before||[]).filter(f=>!next.has(f.id))
  const reduced=removed.length||folders.some(f=>f.role==='read'&&prev.get(f.id)?.role==='write')
  return '<div class="access-root">'+icon('hard-drive')+tr('Мой диск')+' · '+folders.length+'</div>'+
   (folders.length?'<ul>'+folders.map(f=>row(f,prev.get(f.id),editing,false)).join('')+'</ul>'+
   notice(tr('Читатель может смотреть и скачивать. Редактор может также добавлять, менять и удалять файлы.')):notice(tr('Нет доступа к общим папкам.')))+
   (removed.length?'<div class="access-lost">'+tr('Доступ будет закрыт')+'</div><ul class="access-removed">'+removed.map(f=>row(f,f,true,true)).join('')+'</ul>':'')+
   (reduced?notice(tr('Скачанные ранее копии останутся у участника.')):'')
 }
 function attach(member){
  const form=dlg.querySelector('form')
  form.insertAdjacentHTML('afterbegin','<details class="access-preview"><summary>'+icon('eye')+
   tr('Что увидит участник')+icon('chevron-down')+'</summary><div aria-live="polite"></div></details>')
  const panel=form.firstElementChild,view=panel.querySelector('div')
  let version=0,timer
  function refresh(){
   const requestID=++version
   clearTimeout(timer)
   view.replaceChildren()
   view.classList.remove('access-many')
   if(!panel.open)return
   const grants=choices(Object.fromEntries(new FormData(form)))
   if(!member&&!Object.keys(grants).length){view.textContent=tr('Выберите хотя бы одну папку.');return}
   view.textContent=tr('Загрузка…')
   const current=()=>requestID===version&&panel.open&&panel.isConnected&&dlg.open
   timer=setTimeout(async()=>{
    if(!current())return
    const data={grants}
    if(member)Object.assign(data,{username:member.username,groupRev:member.groupRev||''})
    try{
     const result=await api('shared-preview-change',data)
     if(!current())return
     view.innerHTML=render(result,!!member)
     view.classList.toggle('access-many',view.querySelectorAll('li').length>6)
     view.scrollTop=0
    }catch(e){if(current())view.textContent=e.message}
   },120)
  }
  panel.ontoggle=refresh
  form.addEventListener('change',e=>{if(e.target.matches('select[name^=folder]'))refresh()})
 }
 return {attach}
})()
