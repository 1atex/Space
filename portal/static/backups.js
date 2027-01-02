'use strict'
const BackupUI=(()=>{
 const locale=SpaceLang.locale
 const local=(t,format)=>new Date(t).toLocaleString(locale,format)
 const when=t=>t?local(t,{day:'numeric',month:'short',hour:'2-digit',minute:'2-digit'}):'—'
 const day=t=>new Date(t).setHours(0,0,0,0)
 const shortDate=t=>local(t,{day:'numeric',month:'long',year:'numeric'})
 const month=t=>day(new Date(t).setDate(1))
 const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms))
 const validJob=id=>/^[a-f0-9]{32}$/.test(id)
 const key=user=>'space.backup-job.'+user
 let current=null,result=null,canSleep=()=>true
 const active=()=>me?.owner&&mode==='backups'&&$('#backup-job')
 const tree=task=>task?.action==='restore-tree'
 const restoring=()=>current?.action==='restore'||tree(current)
 const owner=task=>current===task&&task.user===me?.username&&me?.owner
 const number=n=>(n||0).toLocaleString(locale)
 const jobLabel=(waiting,label)=>waiting?tr('Нет связи с сервером. Пробуем подключиться снова.'):label

 function reset(){
  if(current)try{sessionStorage.removeItem(key(current.user))}catch{}
  current=result=null
  canSleep=()=>true
 }

 function treeStatus(task){
  const d=task.data||{}
  const halted=d.state==='paused'||d.state==='error'
  const preparing=!halted&&d.phase!=='restore'
  const label=jobLabel(task.waiting,d.state==='paused'?tr('Восстановление приостановлено'):d.error||
   (preparing?tr('Готовим файлы из снимка…'):tr('Восстанавливаем папку…')))
  const progress=preparing&&!d.doneBytes?'':' value="'+((d.size?d.doneBytes:d.doneFiles)||0)+'" max="'+(d.size||d.files||1)+'"'
  const totals=d.files!=null?tr('Файлов')+' '+number(d.doneFiles)+' / '+number(d.files)+' · '+size(d.doneBytes||0)+' / '+size(d.size||0):''
  const note=halted?tr('Продолжите в течение двух часов с начала задания.'):tr('Оставайтесь в аккаунте до завершения восстановления.')
  const action=halted?tr('Возобновить'):tr('Пауза')
  return '<div class="tm-job"><strong>'+esc(label)+'</strong><small>'+esc(d.path||'')+'</small>'+
   '<progress aria-label="'+esc(label)+'"'+progress+'></progress><small>'+esc(totals)+(totals?'<br>':'')+note+'</small></div>'+
   '<button class="outline" type="button" data-control="'+(halted?'resume':'pause')+'"'+
   (task.changing||task.waiting||!task.job?' disabled':'')+'>'+action+'</button>'+
   (halted?'<button class="flat" type="button" data-control="dismiss">'+tr('Скрыть')+'</button>':'')
 }

 async function control(task,action){
  if(!owner(task)||task.changing)return
  if(action==='dismiss'){
   modal(tr('Скрыть задание?'),notice(tr('Вы не сможете продолжить его из этого окна. Уже созданные копии останутся на диске.')),tr('Скрыть'),()=>{
    dlg.close()
    if(owner(task)){reset();jobStatus()}
   })
   return
  }
  task.changing=true
  jobStatus()
  try{
   const {job}=await api('backups',{action,job:task.job})
   if(!owner(task))return
   if(job!==task.job)throw Error(tr('Нет ответа от сервера'))
   if(action==='resume'){
    task.data={...task.data,state:'running',error:''}
    follow(task)
   }
  }catch(e){if(owner(task))toast(e.message)}
  finally{
   task.changing=false
   if(owner(task))jobStatus()
  }
 }

 function jobStatus(){
  if(!active())return
  const working=current?.action==='save'?tr('Создаём резервную копию…'):tr('Восстанавливаем файл. Не выходите из аккаунта до завершения.')
  const link=result?.folder?'<a href="'+esc(folderLink(result.path))+'">'+tr('Открыть папку')+icon('arrow-right')+'</a>':
   result?.path?'<a href="#browse-file/'+encodeURIComponent(result.path.slice(1))+'">'+esc(tr('Показать в папке'))+icon('arrow-right')+'</a>':''
  const msg=result?.error||result?.message
  const box=$('#backup-job'),task=current
  const focus=box.contains(document.activeElement)?document.activeElement.dataset.control:null
  box.innerHTML=tree(task)?treeStatus(task):task?icon('refresh-cw')+esc(jobLabel(task.waiting,working)):
   msg?icon(result.error?'circle-alert':'circle-check')+'<span>'+esc(msg)+(result.path?'<small>'+esc(result.path)+'</small>':'')+'</span>'+link:''
  for(const button of box.querySelectorAll('[data-control]')){
   button.onclick=()=>control(task,button.dataset.control)
   if(focus===button.dataset.control)button.focus({preventScroll:true})
  }
  for(const button of document.querySelectorAll('#backups [data-task]'))button.disabled=!!current||button.hasAttribute('data-unavailable')
 }
 async function waitFor(job,alive,onWait,onProgress){
  const start=Date.now()
  while(alive()){
   await delay(Date.now()-start<30000||onProgress?1500:7000)
   if(!alive())return
   let data
   try{data=await api('backups?job='+job)}
   catch(e){
    if(!onWait||(e.status&&e.status<500&&e.status!==429))throw e
    onWait(true);continue
   }
   if(!alive())return
   onWait?.(false)
   if(data.state==='done')return data
   if(onProgress){
    onProgress(data)
    if(data.state==='paused'||(data.state==='error'&&data.retryable))return
   }
   if(!['queued','running'].includes(data.state))throw Error(data.error||tr('Задание не выполнено. Обновите список и повторите попытку.'))
  }
 }
 async function follow(task){
  jobStatus()
  try{
   const data=await waitFor(task.job,()=>owner(task),waiting=>{
    if(owner(task)&&waiting!==!!task.waiting){task.waiting=waiting;jobStatus()}
   },tree(task)?data=>{
    if(JSON.stringify(data)===JSON.stringify(task.data))return
    task.data=data
    jobStatus()
   }:null)
   if(!owner(task)||!data)return
   result=task.action==='save'?{message:tr('Резервная копия создана')}:
    tree(task)?{path:data.path,folder:true,message:tr('Папка восстановлена в отдельную копию')}:
    {path:data.path,message:tr('Копия файла восстановлена')}
  }catch(e){
   if(!owner(task))return
   result={error:e.message}
  }
  current=null
  try{sessionStorage.removeItem(key(task.user))}catch{}
  if(!active())toast(result.message||result.error)
  else{
   jobStatus()
   if(!result.error&&task.action==='save')await render()
  }
 }
 function resume(){
  if(current)return
  try{
   const saved=sessionStorage.getItem(key(me.username))
   if(!saved)return
   const {job,user,action}=JSON.parse(saved)
   if(user===me.username&&validJob(job)&&['save','restore','restore-tree'].includes(action)){
    current={job,user,action}
    follow(current)
   }
  }catch{}
 }
 async function submitTask(payload){
  if(current||!me?.owner)return
  const task=current={action:payload.action,user:me.username}
  result=null
  jobStatus()
  try{
   const {job}=await api('backups',payload)
   if(!owner(task))return
   if(!validJob(job))throw Error(tr('Нет ответа от сервера'))
   task.job=job
   try{sessionStorage.setItem(key(task.user),JSON.stringify(task))}catch{}
   if(active())dlg.close()
   follow(task)
   if(tree(task))$('#backup-job')?.scrollIntoView({block:'center'})
   return true
  }catch(e){
   if(!owner(task))return
   current=null
   jobStatus()
   throw e
  }
 }

 function status(d){
  const server=(title,up)=>'<span class="bk-server"><i class="'+(up?'online':'')+'"></i>'+title+'<small>'+(up?tr('В сети'):tr('Нет связи'))+'</small></span>'
  const metric=(title,t)=>'<div><small>'+title+'</small><strong>'+esc(when(t))+'</strong></div>'
  const warning=d.error||(!d.online?tr('Резервный сервер недоступен. Проверьте подключение и обновите страницу.'):'')
  const quota=d.limitBytes>0&&Number.isFinite(d.usedBytes)?'<div class="bk-space"><small>'+tr('Хранилище копий')+'</small>'+meter(d.usedBytes,d.limitBytes)+'</div>':''
  return '<details class="bk-health"'+(matchMedia('(min-width: 701px)').matches?' open':'')+'><summary class="bk-servers">'+server(tr('Основной сервер'),d.primary)+server(tr('Резервный сервер'),d.online)+
   (d.checkedAt?'<small>'+tr('Обновлено')+' · '+esc(when(d.checkedAt))+'</small>':'')+icon('chevron-down')+'</summary><div class="bk-metrics">'+
   metric(tr('Последняя копия'),d.lastSuccess)+metric(tr('Проверка данных'),d.verifiedAt)+metric(tr('Следующая копия'),d.nextRun)+quota+'</div></details>'+
   (warning?'<div class="bk-alert">'+icon('circle-alert')+'<span>'+esc(warning)+'</span>'+act('refresh','refresh-cw',tr('Обновить'),'flat')+'</div>':'')
 }

 async function mount(view,id){
  canSleep=()=>true
  const alive=()=>id===seq&&me?.owner&&mode==='backups'
  const data=await api('backups')
  if(typeof data.enabled!=='boolean')throw Error(tr('Нет ответа от сервера'))
  if(!alive())return
  const search=$('.find input')
  if(!data.enabled){
   view.innerHTML=title(screens.backups)+empty('shield-check',tr('Резервные копии не настроены'),tr('Подключите службу резервного копирования на сервере Veldisk.'))
   search.disabled=true
   return
  }
  const snapshots=(data.snapshots||[]).slice().sort((a,b)=>b.at-a.at)
  const days=new Map()
  for(const s of snapshots){
   const key=day(s.at)
   if(!days.has(key))days.set(key,[])
   days.get(key).push(s)
  }
  const months=[...new Set([...days.keys()].map(month))]
  const disabled=data.busy||!data.online||!data.primary
  const create='<button class="primary" data-task="save">'+icon('cloud-upload')+(data.busy?tr('Копирование…'):tr('Создать копию'))+'</button>'
  view.innerHTML='<div id="backups">'+title('Veldisk Time Machine',create)+status(data)+
   '<div id="backup-job" role="status"></div><div class="bk-work"></div></div>'
  const save=$('#backups [data-task="save"]')
  save.toggleAttribute('data-unavailable',disabled)
  save.onclick=()=>modal(tr('Создать резервную копию?'),notice(tr('Задание выполнится на сервере. Автоматическое расписание сохранится.')),tr('Создать копию'),()=>submitTask({action:'save'}))
  jobStatus()
  const work=$('#backups .bk-work')
  if(!snapshots.length){
   search.disabled=true
   work.innerHTML=empty('clock-3',data.online?tr('Снимков пока нет'):tr('Снимки недоступны'),data.online?tr('Создайте первую копию или дождитесь запуска по расписанию.'):tr('Обновите страницу, когда сервер будет в сети.'))
   return
  }
  let chosen=snapshots[0],monthIndex=0,folder='/',request=0,entries=[],limit=100,preview=false
  const compact=matchMedia('(max-width: 700px), (min-width: 851px) and (max-width: 945px)')
  work.innerHTML='<details class="bk-calendar" '+(compact.matches?'':'open')+'><summary></summary><div id="bk-month"></div></details>'+
   '<section class="bk-browser"><header></header><div class="bk-crumbs"></div><div class="tm-tools"></div><div id="bk-files"></div></section>'
  const calendar=$('.bk-calendar'),monthBox=$('#bk-month'),header=$('.bk-browser header'),crumbs=$('.bk-crumbs'),tools=$('.tm-tools'),files=$('#bk-files')
  const clock=t=>local(t,{hour:'2-digit',minute:'2-digit',second:'2-digit',hour12:false})
  function drawMonth(){
   const showing=new Date(months[monthIndex]),year=showing.getFullYear(),m=showing.getMonth()
   const monthTitle=local(showing,{month:'long',year:'numeric'})
   const nav=(dir,i,label,off)=>'<button type="button" class="square" data-month="'+dir+'" aria-label="'+esc(label)+'"'+(off?' disabled':'')+'>'+icon(i)+'</button>'
   calendar.querySelector('summary').innerHTML=icon('clock-3')+tr('Выбрать дату и время')+icon('chevron-down')
   const grid=[]
   for(let i=0;i<7;i++)grid.push('<small>'+esc(local(new Date(2024,0,1+i),{weekday:'short'}))+'</small>')
   for(let i=0;i<(showing.getDay()+6)%7;i++)grid.push('<span></span>')
   const count=new Date(year,m+1,0).getDate()
   for(let i=1;i<=count;i++){
    const t=+new Date(year,m,i)
    grid.push(days.has(t)?'<button type="button" data-day="'+t+'" aria-pressed="'+(day(chosen.at)===t)+'" aria-label="'+esc(shortDate(t))+'">'+i+'</button>':'<span>'+i+'</span>')
   }
   const points=months[monthIndex]===month(chosen.at)?days.get(day(chosen.at)):[]
   const ticks=points.map((s,i)=>'<button type="button" data-tick="'+i+'" aria-pressed="'+(s===chosen)+'">'+
    '<span>'+esc(clock(s.at))+'</span><small>'+size(s.bytes)+'</small></button>').join('')
   monthBox.innerHTML='<header><h3>'+esc(monthTitle)+'</h3>'+nav(1,'arrow-left',tr('Предыдущий месяц со снимками'),monthIndex===months.length-1)+nav(-1,'arrow-right',tr('Следующий месяц со снимками'),monthIndex===0)+
    '</header><div class="bk-grid">'+grid.join('')+'</div><small class="bk-caption">'+tr('Дни с резервными копиями')+'</small>'+
    (ticks?'<div class="tm-times"><h3>'+esc(shortDate(chosen.at))+'</h3><div role="group" aria-label="'+tr('Время снимка')+'">'+ticks+'</div></div>':'')
   const selected=monthBox.querySelector('[data-tick][aria-pressed=true]')
   if(selected)selected.parentElement.scrollTop=Math.max(0,selected.offsetTop-56)
  }
  monthBox.onclick=e=>{
   const b=e.target.closest('button')
   if(!b)return
   if(b.dataset.month){
    monthIndex+=Number(b.dataset.month)
    drawMonth()
    const next=monthBox.querySelector('[data-month="'+b.dataset.month+'"]')
    ;(next.disabled?monthBox.querySelector('button:not(:disabled)'):next)?.focus()
   }else if(b.dataset.day){
    const points=days.get(Number(b.dataset.day))
    if(compact.matches&&points.length===1)calendar.open=false
    choose(points[0])
    monthBox.querySelector('[data-day="'+b.dataset.day+'"]')?.focus({preventScroll:true})
   }else if(b.dataset.tick){
    if(compact.matches)calendar.open=false
    choose(days.get(day(chosen.at))[Number(b.dataset.tick)])
    monthBox.querySelector('[data-tick="'+b.dataset.tick+'"]')?.focus({preventScroll:true})
   }
  }
  function choose(snapshot){
   if(!snapshot)return
   chosen=snapshot
   monthIndex=months.indexOf(month(chosen.at))
   drawMonth()
   const index=snapshots.indexOf(chosen)
   const step=(by,i,hint)=>'<button class="square" data-step="'+by+'" title="'+hint+'" aria-label="'+hint+'"'+(snapshots[index+by]?'':' disabled')+'>'+icon(i)+'</button>'
   header.innerHTML='<div><h2>'+esc(shortDate(chosen.at))+' · '+esc(clock(chosen.at))+'</h2><small>'+tr('Размер снимка')+' · '+size(chosen.bytes)+'</small></div>'+
    '<div class="tm-steps">'+step(1,'arrow-left',tr('Предыдущий снимок'))+step(-1,'arrow-right',tr('Следующий снимок'))+'</div>'
   header.onclick=e=>{
    const b=e.target.closest('[data-step]')
    if(!b)return
    choose(snapshots[index+Number(b.dataset.step)])
    header.querySelector('[data-step="'+b.dataset.step+'"]')?.focus({preventScroll:true})
   }
   if(data.online){
    if(preview)compare()
    else list(folder)
   }else{
    search.disabled=true
    crumbs.hidden=true
    files.innerHTML=empty('cloud',tr('Снимки недоступны'),tr('Обновите страницу, когда сервер будет в сети.'))
   }
  }
  function browseTools(){
   tools.innerHTML=folder==='/'?'<small>'+esc(tr('Откройте папку в снимке, чтобы сравнить её с диском.'))+'</small>':
    '<small>'+tr('Содержимое снимка')+'</small><button class="outline" type="button" data-compare>'+icon('arrow-up-down')+tr('Сравнить с диском')+'</button>'
   if(!data.tree)tools.innerHTML='<small>'+tr('Для восстановления папок обновите службу резервного копирования. Отдельные файлы доступны как раньше.')+'</small>'
  }

  function previewHeader(){
   tools.innerHTML='<button class="flat" type="button" data-browse>'+icon('arrow-left')+tr('К файлам')+'</button>'
  }

  tools.onclick=e=>{
   if(e.target.closest('[data-compare]'))compare()
   if(e.target.closest('[data-browse]'))list(folder)
  }

  function folderDetails(d){
   return tr('Файлов')+' '+number(d.files)+' · '+tr('Папок')+' '+number(d.dirs)+' · '+size(d.size)
  }

  function compareSummary(d,job,order){
   const badge=(kind,n,label)=>'<span class="tm-badge tm-'+kind+'">'+label+' <strong>'+number(n)+'</strong></span>'
   const free=d.availableBytes<0?tr('Без квоты'):size(d.availableBytes)
   const top='<section class="tm-overview"><h3>'+tr('Изменения на диске после снимка')+'</h3>'+
    '<div class="tm-badges">'+badge('added',d.added,tr('Добавлено'))+badge('modified',d.modified,tr('Изменено'))+
    badge('deleted',d.deleted,tr('Удалено'))+badge('same',d.same,tr('Без изменений'))+'</div>'+
    '<small>'+tr('Сравнение по имени, типу, размеру и дате. Содержимое файлов не проверяется.')+'</small></section>'
   const reason=d.availableBytes>=0&&d.availableBytes<d.size?tr('Недостаточно места в общей папке.'):tr('Восстановление этой папки недоступно.')
   const space='<div class="tm-space"><div><strong>'+tr('Копия из снимка')+'</strong><small>'+folderDetails(d)+'</small></div>'+
    '<div><strong>'+tr('Свободно')+'</strong><small>'+free+'</small></div></div>'
   previewHeader()
   tools.insertAdjacentHTML('beforeend','<button class="primary" data-task="restore-tree" type="button"'+
    (d.canRestore?'':' disabled data-unavailable')+'>'+icon('folder-plus')+tr('Восстановить папку')+'</button>')
   jobStatus()
   tools.querySelector('[data-task]').onclick=()=>{
    if(!alive()||request!==order||current||!d.canRestore)return
    const name=folder.split('/').pop(),root=folder.split('/')[1]
    modal(tr('Восстановить папку?'),'<div class="bk-source">'+icon('folder')+'<strong>'+esc(name)+'</strong><small>'+
     esc(when(chosen.at))+' · '+folderDetails(d)+'</small></div>'+
     notice(tr('В корне общей папки')+(locale==='ru'?' «'+root+'» ':' “'+root+'” ')+tr('появится отдельная копия. Текущие файлы останутся на месте.'))+
     notice(tr('Участники с доступом увидят файлы по мере восстановления. При паузе готовые копии останутся доступны.'))+
     notice(tr('Оставайтесь в аккаунте до завершения восстановления.')),
     tr('Создать отдельную копию'),async()=>{
      if(!alive()||request!==order)return
      if(await submitTask({action:'restore-tree',preview:job})&&alive()&&request===order)list(folder)
     })
   }
   return top+space+(d.canRestore?'':'<p class="tm-warning">'+icon('circle-alert')+reason+'</p>')
  }

  function drawChanges(d,job,order){
   const labels={added:tr('Добавлено'),modified:tr('Изменено'),deleted:tr('Удалено'),same:tr('Без изменений')}
   const rows=(d.items||[]).map(item=>{
    const change=Object.hasOwn(labels,item.change)?item.change:'same'
    const relative=item.path.startsWith(folder+'/')?item.path.slice(folder.length+1):item.path
    return '<div class="tm-row">'+fileicon({...item,name:relative})+'<span>'+esc(relative)+'</span><small>'+
     (item.dir?tr('Папка'):size(item.size))+'</small><span class="tm-kind tm-'+change+'">'+labels[change]+'</span></div>'
   })
   const pageButton=(offset,i,text)=>'<button type="button" class="square" data-page="'+(d.page+offset)+'" aria-label="'+text+'"'+
    (d.page+offset<0||d.page+offset>=d.pages?' disabled':'')+'>'+icon(i)+'</button>'
   const pager=d.pages>1?'<div class="tm-pages">'+pageButton(-1,'arrow-left',tr('Предыдущая страница'))+number(d.page+1)+' / '+
    number(d.pages)+pageButton(1,'arrow-right',tr('Следующая страница'))+'</div>':''
   files.innerHTML=compareSummary(d,job,order)+pager+(rows.join('')||empty('folder-open',tr('Папка пуста'),''))+pager
   for(const button of files.querySelectorAll('[data-page]'))button.onclick=async()=>{
    for(const b of files.querySelectorAll('[data-page]'))b.disabled=true
    try{
     const next=await api('backups?job='+job+'&page='+button.dataset.page)
     if(!alive()||request!==order)return
     if(next.state!=='done')throw Error(next.error||tr('Нет ответа от сервера'))
     drawChanges(next,job,order)
     files.querySelector('.tm-pages')?.scrollIntoView({block:'center'})
    }catch(e){
     if(!alive()||request!==order)return
     toast(e.message)
     drawChanges(d,job,order)
    }
   }
  }

  async function compare(){
   if(folder==='/'||!data.tree)return
   const order=++request
   const valid=()=>alive()&&order===request
   preview=true
   entries=[]
   search.value=''
   search.disabled=true
   previewHeader()
   files.innerHTML='<div class="loading">'+tr('Сравниваем снимок с диском…')+'</div>'
   try{
    const {job}=await api('backups',{action:'tree',snapshot:chosen.id,path:folder})
    if(!valid())return
    if(!validJob(job))throw Error(tr('Нет ответа от сервера'))
    const diff=await waitFor(job,valid)
    if(valid())drawChanges(diff,job,order)
   }catch(e){
    if(!valid())return
    files.innerHTML=empty('circle-alert',e.message,tr('Выберите другую папку или дату.'))+'<button type="button" class="outline bk-retry">'+tr('Повторить')+'</button>'
   }
  }
  function drawFiles(){
   const q=search.value.trim().toLocaleLowerCase()
   let shown=0
   const rows=[]
   for(const [index,f] of entries.entries()){
    if(!f.name.toLocaleLowerCase().includes(q))continue
    if(++shown>limit)break
    const name=esc(f.name)
    const details=f.dir?'':size(f.size)+(f.modified?' · '+esc(when(f.modified)):'')+(f.delta?' · '+esc(f.delta):'')
    const entry=fileicon(f)+'<span>'+name+(details?'<small>'+details+'</small>':'')+'</span>'
    if(f.dir){
     rows.push('<button type="button" class="bk-file directory" data-folder="'+index+'">'+entry+icon('chevron-right')+'</button>')
    }else{
     const large=f.size>64*1024**3
     const restore=large?'<small>'+tr('Лимит 64 ГиБ')+'</small>':
      '<button class="flat" data-task="restore" data-file="'+index+'" aria-label="'+esc(tr('Восстановить')+' '+f.name)+'"'+(current?' disabled':'')+'>'+icon('refresh-cw')+'<span>'+tr('Восстановить')+'</span></button>'
     rows.push('<div class="bk-file">'+entry+restore+'</div>')
    }
   }
   if(shown>limit)rows.push('<button type="button" class="flat bk-more">'+tr('Показать ещё')+'</button>')
   files.innerHTML=rows.join('')||empty(q?'search':'folder-open',q?tr('Ничего не найдено'):folder==='/'?tr('Нет общих папок в этом снимке'):tr('Папка пуста'),
    q?tr('Попробуйте другое название.'):folder==='/'?tr('Доступны только действующие общие папки.'):tr('Выберите другую папку или дату.'))
  }
  async function list(target){
   const order=++request
   const valid=()=>alive()&&order===request
   search.value=''
   search.disabled=true
   limit=100
   entries=[]
   folder=target
   preview=false
   browseTools()
   const trail=[tr('Общие папки'),...folder.split('/').filter(Boolean)]
   crumbs.innerHTML=trail.map((label,i)=>'<button data-depth="'+i+'">'+esc(label)+'</button>').join(icon('chevron-right'))
   crumbs.onclick=e=>{
    const button=e.target.closest('button')
    if(button)list('/'+trail.slice(1,Number(button.dataset.depth)+1).join('/'))
   }
   files.innerHTML='<div class="loading">'+tr('Загрузка…')+'</div>'
   try{
    const {job}=await api('backups',{action:'list',snapshot:chosen.id,path:target})
    if(!valid())return
    if(!validJob(job))throw Error(tr('Нет ответа от сервера'))
    const data=await waitFor(job,valid)
    if(!valid())return
    const sort=new Intl.Collator(locale,{numeric:true,sensitivity:'base'})
    entries=(data.items||[]).map(f=>({...f,name:f.path.split('/').pop()}))
     .sort((a,b)=>Number(b.dir)-Number(a.dir)||sort.compare(a.name,b.name))
    search.disabled=false
    drawFiles()
    if(target!=='/'&&entries.some(f=>!f.dir)){
     const live=await api(url('files',target)).catch(()=>null)
     if(!valid()||!Array.isArray(live?.items))return
     const byName=new Map(live.items.map(f=>[f.name,f]))
     for(const f of entries){
      if(f.dir)continue
      const now=byName.get(f.name)
      if(!now)f.delta=tr('Нет на диске')
      else if(now.dir||now.size!==f.size)f.delta=tr('Размер или тип изменился')
      else if(now.modified&&f.modified&&Math.floor(f.modified/1000)!==Math.floor(now.modified/1000))f.delta=tr('Дата изменения отличается')
     }
     drawFiles()
    }
   }catch(e){
    if(valid())files.innerHTML=empty('circle-alert',e.message,'')+'<button type="button" class="outline bk-retry">'+tr('Повторить')+'</button>'
   }
  }
  search.oninput=()=>{if(!search.disabled){limit=100;drawFiles()}}
  files.onclick=e=>{
   const b=e.target.closest('button')
   if(!b||!alive())return
   if(b.classList.contains('bk-retry'))return preview?compare():list(folder)
   if(b.classList.contains('bk-more')){limit+=100;return drawFiles()}
   if(b.dataset.folder)return list(entries[b.dataset.folder].path)
   const f=entries[b.dataset.file]
   if(!f||current)return
   const destination=f.path.split('/')[1]
   const payload={action:'restore',snapshot:chosen.id,path:f.path}
   modal(tr('Восстановить копию файла?'),'<div class="bk-source">'+fileicon(f)+'<strong>'+esc(f.name)+'</strong><small>'+esc(when(chosen.at))+' · '+size(f.size)+'</small></div>'+
    notice(tr('Новая копия появится в корне общей папки')+(locale==='ru'?' «'+destination+'». ':' “'+destination+'”. ')+tr('Текущий файл останется без изменений.'))+
    notice(tr('Копию увидят все, у кого сейчас есть доступ к папке. Это окно можно закрыть. Не выходите из аккаунта до завершения восстановления.')),
    tr('Восстановить копию'),()=>submitTask(payload))
  }
  canSleep=()=>chosen===snapshots[0]&&monthIndex===0&&folder==='/'&&limit===100
  choose(chosen)
 }
 return {mount,resume,reset,restoring,release:()=>{canSleep=()=>true},busy:()=>!!current,canSleep:()=>canSleep()}
})()
