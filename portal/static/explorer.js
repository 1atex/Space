'use strict'
const Explorer=(()=>{
 const selected=new Set()
 let view='list',sort='name',descending=false,visible=[],anchor,clipboard
 const active=()=>me&&mode==='files'&&path&&$('#fm-bar')&&!DiskSearch.active()
 const selecting=()=>!!(active()&&selected.size)
 const button=(cmd,i,label,style='flat')=>act('fm-'+cmd,i,label,style)
 const key=k=>'space.browser.'+encodeURIComponent(me.username)+'.'+k
 function saved(k){
  try{
   const data=JSON.parse(localStorage.getItem(key(k))||'[]')
   return data.filter(x=>typeof x.path==='string'&&x.path.startsWith('/')&&me.folders.some(f=>f.id===x.id&&f.name===x.path.split('/')[1]&&!RootUI.hidden(f)))
  }catch{return []}
 }
 function remember(k,p,dir,remove=false){
  const root=me.folders.find(f=>f.name===p.split('/')[1])
  if(!root)return
  const list=saved(k).filter(x=>x.path!==p)
  if(!remove)list.unshift({id:root.id,path:p,dir})
  try{localStorage.setItem(key(k),JSON.stringify(list.slice(0,k==='recent'?24:200)))}catch{if(k!=='recent')toast(SpaceLang.desktop?tr('Не удалось сохранить настройки Veldisk.'):tr('Разрешите браузеру сохранять настройки.'))}
 }
 const shortcuts=()=>button('recent','clock-3',tr('Недавние'))+button('favorites','star',tr('Избранное'))
 function library(k){
  const list=saved(k)
  const buttons=list.map((f,i)=>'<div class="fm-shortcut"><a class="flat" href="'+(f.dir?folderLink(f.path):url('download',f.path))+'">'+icon(f.dir?'folder':'download')+esc(f.path)+'</a>'+button('forget-'+k+':'+i,'x',tr('Убрать из списка'),'')+'</div>').join('')
  modal(k==='recent'?tr('Недавние'):tr('Избранное'),notice(SpaceLang.desktop?tr('Только в этом профиле Veldisk.'):tr('Только в этом браузере.'))+(buttons||notice(tr('Список пуст.'))))
 }
 function toolbar(){
  return '<div id="fm-bar"><input id="fm-all" type="checkbox" aria-label="'+tr('Выбрать всё')+'"><div id="fm-count"></div><div id="fm-batch"></div><div id="fm-view"></div></div>'
 }
 function bind(){
  selected.clear();anchor=null
  $('#pickTree').onchange=e=>tree([...e.target.files]).catch(showError)
  if(!path)return
  remember('recent',path,true)
  $('#fm-all').onchange=e=>all(e.target.checked)
  $('#rows').addEventListener('click',e=>{
   const row=e.target.closest('[data-file]')
   if(!row)return
   const i=+row.dataset.file,f=items[i]
   if(e.target.closest('a.entry')&&!e.ctrlKey&&!e.metaKey&&!e.shiftKey){remember('recent',path+'/'+f.name,f.dir);return}
   if(e.target.closest('button'))return
   if(e.target.closest('a'))e.preventDefault()
   const from=visible.indexOf(anchor),to=visible.indexOf(i)
   const range=e.shiftKey&&from>=0?visible.slice(Math.min(from,to),Math.max(from,to)+1):[i]
   const add=!selected.has(i)
   for(const j of range)add?selected.add(j):selected.delete(j)
   anchor=i;sync()
  })
 }
 function rows(ok){
  const collator=new Intl.Collator(SpaceLang.locale,{numeric:true,sensitivity:'base'})
  visible=items.map((_,i)=>i).filter(i=>ok(items[i].name))
  visible.sort((a,b)=>{
   const x=items[a],y=items[b]
   return Number(y.dir)-Number(x.dir)||(descending?-1:1)*((sort==='name'?0:x[sort]-y[sort])||collator.compare(x.name,y.name))
  })
  const shown=new Set(visible)
  for(const i of selected)if(!shown.has(i))selected.delete(i)
  return visible.map(i=>{
   const f=items[i],p=path+'/'+f.name
   const target=f.dir?'href="'+folderLink(p)+'"':'href="'+url('download',p)+'"'+(pic(f.name)?' data-do="preview:'+i+'"':'')
   return '<div class="row fm-item" data-file="'+i+'"><input class="fm-check" type="checkbox" aria-label="'+esc(tr('Выбрать')+' '+f.name)+'">'+
    '<a class="entry" '+target+' title="'+esc(f.name)+'">'+fileicon(f)+'<span>'+esc(f.name)+'</span></a><small class="date">'+date(f.modified)+'</small><small>'+(f.dir?'':size(f.size))+'</small>'+
    SpaceUI.publishButton(f,i)+act((f.dir?'sh-linkitem:':'share:')+i,'link-2',tr('Поделиться'))+act('more:'+i,'ellipsis',tr('Действия'))+'</div>'
  }).join('')
 }
 function all(on){selected.clear();if(on)for(const i of visible)selected.add(i);sync()}
 function batch(){
  return button('zip','file-archive',tr('Скачать ZIP'))+button('copy','copy',tr('Копировать'))+(writable?button('move','arrow-right',tr('Переместить'))+button('remove','trash-2',tr('Удалить'),'flat red'):'')
 }
 function sync(){
  if(!$('#fm-bar'))return
  const n=selected.size
  $('#fm-all').checked=!!n&&n===visible.length
  $('#fm-all').indeterminate=!!n&&n<visible.length
  $('#fm-all').disabled=!visible.length
  $('#fm-count').textContent=n?tr('Выбрано')+' · '+n:tr('Элементы')+' · '+visible.length
  $('#fm-batch').innerHTML=n?batch():writable&&clipboard?.user===me.username?button('paste','files',tr('Вставить')):''
  $('#fm-view').innerHTML=n?button('clear','x',tr('Снять выделение'),''):
   '<select aria-label="'+tr('Сортировка')+'">'+[['name',tr('По имени')],['size',tr('По размеру')],['modified',tr('По дате')]].map(([k,t])=>'<option value="'+k+'" '+(sort===k?'selected':'')+'>'+t+'</option>').join('')+'</select>'+
   button('order','arrow-up-down',descending?tr('По возрастанию'):tr('По убыванию'),'')+
   button('view',view==='list'?'layout-grid':'list',view==='list'?tr('Плитка'):tr('Список'),'')
  const select=$('#fm-view select')
  if(select)select.onchange=()=>{sort=select.value;descending=sort!=='name';refreshRows()}
  $('#rows').classList.toggle('fm-grid',view==='grid'&&!!visible.length)
  for(const row of document.querySelectorAll('#rows [data-file]')){
   const on=selected.has(+row.dataset.file)
   row.classList.toggle('fm-on',on);row.querySelector('input').checked=on
  }
 }
 function refreshRows(){
  const q=$('.find input').value.trim().toLocaleLowerCase()
  if(visible.length)$('#rows').innerHTML=rows(s=>s.toLocaleLowerCase().includes(q))
  sync()
 }
 function options(f,n){
  const fav=saved('favorites').some(x=>x.path===path+'/'+f.name)
  return button('star:'+n,'star',fav?tr('Убрать из избранного'):tr('В избранное'))+
   button('details:'+n,'info',tr('Свойства'))+button('copy:'+n,'copy',tr('Копировать'))+
   (writable?button('move:'+n,'arrow-right',tr('Переместить')):'')+(f.dir?button('zip:'+n,'file-archive',tr('Скачать ZIP')):'')
 }
 const selection=n=>(n===undefined?[...selected]:[+n]).map(i=>items[i]).filter(Boolean)
 async function run(op,src,files,dest){
  const version=seq
  let completed=0
  try{
   for(const f of files){
    if(seq!==version||!me)throw Error(tr('Операция прервана.'))
    const payload={path:src+'/'+f.name}
    if(dest)payload.to=dest+'/'+f.name
    await api(op,payload)
    completed++
   }
  }catch(e){
   if(version===seq&&me){dlg.close();await render()}
   toast(completed+' / '+files.length+' · '+e.message);return
  }
  if(op==='move')clipboard=null
  if(version===seq&&me){dlg.close();await render();toast(tr('Готово')+' · '+completed)}
 }
 function destination(op,src,files,start=''){
  const version=seq
  modal(op==='copy'?tr('Копировать'):tr('Переместить'),'<div id="fm-destination"></div>',tr('Подтвердить'),()=>{
   if(!target||target===src||blocked(target))throw Error(tr('Выберите другую папку.'))
   return run(op,src,files,target)
  })
  let target='',token=0,access
  const box=$('#fm-destination'),submit=$('dialog [type=submit]')
  const blocked=p=>files.some(f=>f.dir&&(p===src+'/'+f.name||p.startsWith(src+'/'+f.name+'/')))
  async function visit(p){
   const id=++token
   submit.disabled=true;target=''
   box.innerHTML=notice(tr('Загрузка…'))
   const options=p?(await api('files?path='+encodeURIComponent(p))).items.filter(x=>x.dir):me.folders.filter(f=>f.role==='write')
   if(id!==token||version!==seq||!box.isConnected)return
   const root=p.split('/')[1],cross=p&&root!==src.split('/')[1]
   let audience=''
   if(cross&&me.owner){
    access??=api('shared').catch(()=>null)
    const folder=(await access)?.items?.find(f=>f.name===root)
    if(id!==token||version!==seq||!box.isConnected)return
    if(folder?.members?.length)audience=notice(tr('Участники')+' · '+folder.members.map(m=>m.username).join(', '))
   }
   target=p
   box.innerHTML='<header>'+(p?button('up','arrow-left',tr('Назад'),''):'')+'<strong>'+esc(p||tr('Мой диск'))+'</strong></header>'+
    '<div class="fm-picker">'+options.map((f,i)=>'<button class="flat" type="button" data-index="'+i+'" '+(blocked(p+'/'+f.name)?'disabled':'')+'>'+icon('folder')+esc(f.name)+'</button>').join('')+'</div>'+
    notice(tr('Выбрано')+' · '+files.length+' · '+tr('Существующие файлы не перезаписываются.'))+
    (cross?'<p class="fm-warn">'+esc(tr('Файлы будут доступны всем участникам папки')+' «'+root+'».')+'</p>'+audience:'')
   submit.disabled=!p||p===src||blocked(p)
   const back=box.querySelector('[data-do="fm-up"]')
   if(back){back.removeAttribute('data-do');back.onclick=()=>visit(p.slice(0,p.lastIndexOf('/'))).catch(showError)}
   for(const b of box.querySelectorAll('[data-index]'))b.onclick=()=>visit(p+'/'+options[b.dataset.index].name).catch(showError)
  }
  return visit(start)
 }
 async function action(op,n){
  if(op==='fm-recent'||op==='fm-favorites')return library(op.slice(3))
  if(op.startsWith('fm-forget-')){
   const k=op.slice(10),f=saved(k)[n]
   if(f)remember(k,f.path,f.dir,true)
   return library(k)
  }
  if(!active())return
  const files=selection(n),f=files[0],p=f&&path+'/'+f.name
  switch(op){
  case 'fm-view':view=view==='list'?'grid':'list';sync();break
  case 'fm-order':descending=!descending;refreshRows();break
  case 'fm-clear':all(false);break
  case 'fm-folder':$('#pickTree').click();break
  case 'fm-copy':case 'fm-move':return destination(op.slice(3),path,files)
  case 'fm-paste':if(clipboard?.user===me.username&&writable)return destination(clipboard.op,clipboard.src,clipboard.files,path);break
  case 'fm-remove':
   return modal(tr('Переместить в корзину?'),notice(tr('Выбрано')+' · '+files.length+'. '+tr('Удаление затронет всех участников.')),tr('В корзину'),()=>run('delete',path,files))
  case 'fm-star':{
   const remove=saved('favorites').some(x=>x.path===p)
   remember('favorites',p,f.dir,remove);dlg.close();break
  }
  case 'fm-details':
   return modal(f.name,notice(p)+notice((f.dir?tr('Папка'):size(f.size))+' · '+date(f.modified))+
    notice(writable?tr('Редактор'):tr('Только чтение')))
  case 'fm-zip':{
   const link=url('zip',path)+files.map(x=>'&name='+encodeURIComponent(x.name)).join('')
   if(link.length>32000)throw Error(tr('Выберите меньше элементов или скачайте родительскую папку.'))
   const a=document.createElement('a');a.href=link;a.download='';a.click();dlg.close();break
  }
  }
 }
 async function tree(files,folders=new Set(),target=path){
  const entries=files.map(f=>{
   const relative=f.relative||f.webkitRelativePath||f.name
   const parts=relative.split('/')
   if(parts.some(n=>!n||n==='.'||n==='..'||n.includes('\\')))throw Error(tr('Укажите допустимое имя.'))
   for(let j=1;j<parts.length;j++)folders.add(parts.slice(0,j).join('/'))
   return {relative,file:f.file||f}
  })
  return upload(entries,[...folders].sort(),target)
 }
 async function drop(data){
  if(!active()||!writable)return toast(tr('Сначала откройте папку с правом записи.'))
  const version=seq,source=path,files=[],folders=new Set()
  const entries=[...data.items].filter(x=>x.kind==='file').map(x=>x.webkitGetAsEntry?.())
  if(!entries.length||entries.some(x=>!x))return tree([...data.files])
  async function visit(e){
   if(version!==seq)throw Error(tr('Операция прервана.'))
   const relative=e.fullPath.slice(1)
   if(e.isFile){
    const file=await new Promise((ok,fail)=>e.file(ok,fail))
    files.push({file,relative})
   }else if(e.isDirectory){
    folders.add(relative)
    const reader=e.createReader()
    for(;;){
     const children=await new Promise((ok,fail)=>reader.readEntries(ok,fail))
     if(!children.length)break
     for(const child of children)await visit(child)
    }
   }
  }
  for(const entry of entries)await visit(entry)
  if(seq===version)return tree(files,folders,source)
 }
 document.addEventListener('contextmenu',e=>{
  if(dlg.open||!me||mode!=='files'||DiskSearch.active())return
  const row=e.target.closest('[data-file]'),root=e.target.closest('.card')?.querySelector('[data-do^="sh-menu:"]')
  if(!row&&!root)return
  e.preventDefault()
  const i=row&&+row.dataset.file
  if(row&&selected.has(i)&&selected.size>1)modal(tr('Выбрано')+' · '+selected.size,batch())
  else (root||row.querySelector('[data-do^="more:"]')).click()
 })
 document.addEventListener('keydown',e=>{
  if(e.defaultPrevented||!active()||dlg.open||e.target.closest('input:not([type=checkbox]),textarea,select,[contenteditable=true]'))return
  const ctrl=e.ctrlKey||e.metaKey,k=e.code?.startsWith('Key')?e.code.slice(3).toLowerCase():e.key.toLowerCase(),files=selection()
  if(ctrl&&k==='a')all(true)
  else if(k==='escape')all(false)
  else if(ctrl&&(k==='c'||k==='x')&&files.length&&(writable||k==='c')){
   clipboard={user:me.username,src:path,files,op:k==='c'?'copy':'move'}
   all(false);toast(tr('Выберите папку и нажмите «Вставить».'))
  }else if(ctrl&&k==='v'&&clipboard&&writable)action('fm-paste').catch(showError)
  else if(k==='delete'&&writable&&files.length)action('fm-remove').catch(showError)
  else if(k==='f2'&&writable&&files.length===1)nameModal(files[0])
  else if(ctrl&&e.shiftKey&&k==='n'&&writable)$('#view [data-do="mkdir"]').click()
  else return
  e.preventDefault()
 })
 const pending=()=>selecting()||!!(clipboard&&clipboard.user===me?.username)
 const preferences=()=>({view,sort,descending})
 function applyPreferences(data){
  if(!data)return
  if(['list','grid'].includes(data.view))view=data.view
  if(['name','size','modified'].includes(data.sort))sort=data.sort
  descending=data.descending===true
 }
 return {bind,action,toolbar,rows,sync,options,selecting,drop,shortcuts,pending,preferences,applyPreferences}
})()
