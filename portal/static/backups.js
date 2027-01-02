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
 const restoring=()=>current?.action==='restore'
 const owner=task=>current===task&&task.user===me?.username&&me?.owner

 function reset(){
  if(current)try{sessionStorage.removeItem(key(current.user))}catch{}
  current=result=null
 }
 function jobStatus(){
  if(!active())return
  const working=current?.action==='save'?tr('Создаём резервную копию…'):tr('Восстанавливаем файл. Не выходите из аккаунта до завершения.')
  const link=result?.path?'<a href="#browse-file/'+encodeURIComponent(result.path.slice(1))+'">'+esc(tr('Показать в папке'))+icon('arrow-right')+'</a>':''
  const msg=result?.error||result?.message
  $('#backup-job').innerHTML=current?icon('refresh-cw')+esc(current.waiting?tr('Нет связи с сервером. Пробуем подключиться снова.'):working):
   msg?icon(result.error?'circle-alert':'circle-check')+'<span>'+esc(msg)+(result.path?'<small>'+esc(result.path)+'</small>':'')+'</span>'+link:''
  for(const button of document.querySelectorAll('#backups [data-task]'))button.disabled=!!current||button.hasAttribute('data-unavailable')
 }
 async function waitFor(job,alive,onWait){
  const start=Date.now()
  while(alive()){
   await delay(Date.now()-start<30000?1500:7000)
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
   if(!['queued','running'].includes(data.state))throw Error(data.error||tr('Задание не выполнено. Обновите список и повторите попытку.'))
  }
 }
 async function follow(task){
  jobStatus()
  try{
   const data=await waitFor(task.job,()=>owner(task),waiting=>{
    if(owner(task)&&waiting!==!!task.waiting){task.waiting=waiting;jobStatus()}
   })
   if(!owner(task)||!data)return
   result=task.action==='save'?{message:tr('Резервная копия создана')}:{path:data.path,message:tr('Копия файла восстановлена')}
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
   const task=JSON.parse(sessionStorage.getItem(key(me.username)))
   if(task?.user===me.username&&validJob(task.job)&&['save','restore'].includes(task.action)){
    current=task
    follow(task)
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
  }catch(e){
   if(!owner(task))return
   current=null
   jobStatus()
   throw e
  }
 }

 function status(d){
  const server=(title,up)=>'<div class="bk-server"><i class="'+(up?'online':'')+'"></i>'+title+'<small>'+(up?tr('В сети'):tr('Нет связи'))+'</small></div>'
  const metric=(title,t)=>'<div><small>'+title+'</small><strong>'+esc(when(t))+'</strong></div>'
  const warning=d.error||(!d.online?tr('Резервный сервер недоступен. Проверьте подключение и обновите страницу.'):'')
  const quota=d.limitBytes>0&&Number.isFinite(d.usedBytes)?'<div class="bk-space"><small>'+tr('Хранилище копий')+'</small>'+meter(d.usedBytes,d.limitBytes)+'</div>':''
  return '<section class="bk-health"><div class="bk-servers">'+server(tr('Основной сервер'),d.primary)+server(tr('Резервный сервер'),d.online)+
   (d.checkedAt?'<small>'+tr('Обновлено')+' · '+esc(when(d.checkedAt))+'</small>':'')+'</div><div class="bk-metrics">'+
   metric(tr('Последняя копия'),d.lastSuccess)+metric(tr('Проверка данных'),d.verifiedAt)+metric(tr('Следующая копия'),d.nextRun)+quota+'</div></section>'+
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
  view.innerHTML='<div id="backups">'+title(screens.backups,create)+status(data)+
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
  let chosen=snapshots[0],monthIndex=0,folder='/',request=0,entries=[],limit=100
  work.innerHTML='<details class="bk-calendar" '+(matchMedia('(min-width: 701px)').matches?'open':'')+'><summary></summary><div id="bk-month"></div></details>'+
   '<section class="bk-browser"><header></header><div class="bk-crumbs"></div><div id="bk-files"></div></section>'
  const calendar=$('#backups details'),monthBox=$('#bk-month'),header=$('.bk-browser header'),crumbs=$('.bk-crumbs'),files=$('#bk-files')
  function drawMonth(){
   const showing=new Date(months[monthIndex]),year=showing.getFullYear(),m=showing.getMonth()
   const monthTitle=local(showing,{month:'long',year:'numeric'})
   const nav=(dir,i,label,off)=>'<button type="button" class="square" data-month="'+dir+'" aria-label="'+esc(label)+'"'+(off?' disabled':'')+'>'+icon(i)+'</button>'
   calendar.querySelector('summary').innerHTML=icon('clock-3')+esc(shortDate(chosen.at))+icon('chevron-down')
   const grid=[]
   for(let i=0;i<7;i++)grid.push('<small>'+esc(local(new Date(2024,0,1+i),{weekday:'short'}))+'</small>')
   for(let i=0;i<(showing.getDay()+6)%7;i++)grid.push('<span></span>')
   const count=new Date(year,m+1,0).getDate()
   for(let i=1;i<=count;i++){
    const t=+new Date(year,m,i)
    grid.push(days.has(t)?'<button type="button" data-day="'+t+'" aria-pressed="'+(day(chosen.at)===t)+'" aria-label="'+esc(shortDate(t))+'">'+i+'</button>':'<span>'+i+'</span>')
   }
   monthBox.innerHTML='<header><h3>'+esc(monthTitle)+'</h3>'+nav(1,'arrow-left',tr('Предыдущий месяц со снимками'),monthIndex===months.length-1)+nav(-1,'arrow-right',tr('Следующий месяц со снимками'),monthIndex===0)+
    '</header><div class="bk-grid">'+grid.join('')+'</div><small class="bk-caption">'+tr('Дни с резервными копиями')+'</small>'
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
    if(matchMedia('(max-width: 700px)').matches)calendar.open=false
    choose(days.get(Number(b.dataset.day))[0])
    header.querySelector('select').focus({preventScroll:true})
   }
  }
  function choose(snapshot){
   chosen=snapshot
   drawMonth()
   const all=days.get(day(chosen.at))
   const options=all.map((s,i)=>'<option value="'+i+'"'+(s===chosen?' selected':'')+'>'+esc(local(s.at,{hour:'2-digit',minute:'2-digit',second:'2-digit',hour12:false}))+'</option>').join('')
   header.innerHTML='<div><h2>'+esc(shortDate(chosen.at))+'</h2><small>'+tr('Размер снимка')+' · '+size(chosen.bytes)+'</small></div>'+
    '<label>'+tr('Время снимка')+'<select>'+options+'</select></label>'
   header.querySelector('select').onchange=e=>choose(all[Number(e.target.value)])
   if(data.online)list('/')
   else{
    search.disabled=true
    crumbs.hidden=true
    files.innerHTML=empty('cloud',tr('Снимки недоступны'),tr('Обновите страницу, когда сервер будет в сети.'))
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
  search.oninput=()=>{limit=100;drawFiles()}
  files.onclick=e=>{
   const b=e.target.closest('button')
   if(!b||!alive())return
   if(b.classList.contains('bk-retry'))return list(folder)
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
 return {mount,resume,reset,restoring,busy:()=>!!current,canSleep:()=>canSleep()}
})()
