'use strict'
const DeliveryUI=(()=>{
 let poll=0
 const reset=()=>clearTimeout(poll)
 const route=hash=>hash==='delivery'||hash==='delivery/sent'||hash.startsWith('delivery=')
 const button=key=>act('delivery-'+key,'file-archive',tr('Отправить сборку'),'flat')
 const stamp=t=>t?new Date(t).toLocaleString(SpaceLang.locale,{day:'numeric',month:'short',hour:'2-digit',minute:'2-digit'}):''
 const writableRoots=()=>me.folders.filter(f=>f.role==='write'&&!RootUI.hidden(f))
 const active=(box,user)=>box.isConnected&&dlg.open&&me?.username===user
 const note=(i,t)=>'<p class="dl-note">'+icon(i)+'<span>'+esc(t)+'</span></p>'
 const folder=p=>'<div class="dl-source">'+icon('folder')+'<span>'+esc(p)+'</span></div>'
 const next=()=>location.hash==='#delivery/sent'?render():(location.hash='delivery/sent')

 async function pick(p=''){
  const user=me.username
  modal(tr('Выбрать папку'),'<div id="dl-picker">'+notice(tr('Загрузка…'))+'</div>')
  const host=$('#dl-picker')
  try{
   const options=p?(await api('files?path='+encodeURIComponent(p))).items.filter(f=>f.dir):writableRoots()
   if(!active(host,user))return
   host.innerHTML=(p?'<div class="dl-parent"><button type="button" class="square" aria-label="'+tr('На уровень выше')+'">'+icon('arrow-left')+'</button><strong>'+esc(p)+'</strong></div>':notice(tr('Доступны папки с правом записи.')))+
    '<div class="dl-picker-items">'+options.map((f,i)=>'<button type="button" class="flat" data-folder="'+i+'">'+icon('folder')+'<span>'+esc(f.name)+'</span>'+icon('chevron-right')+'</button>').join('')+'</div>'+
    (p?'<button type="button" class="primary">'+tr('Выбрать эту папку')+'</button>':'')
   host.onclick=e=>{
    const b=e.target.closest('button')
    if(!b)return
    if(b.dataset.folder!==undefined)return pick(p+'/'+options[b.dataset.folder].name)
    if(b.classList.contains('primary'))return compose(p)
    pick(p.slice(0,p.lastIndexOf('/')))
   }
  }catch(e){if(active(host,user))host.textContent=e.message}
 }

 async function compose(p){
  if(uploading||dropping)return toast(tr('Дождитесь завершения загрузки.'))
  const user=me.username
  modal(tr('Отправить сборку'),'<div id="dl-wait">'+folder(p)+notice(tr('Загрузка…'))+'</div>')
  const host=$('#dl-wait')
  try{
   if(!p.startsWith('/')||!writableRoots().some(f=>f.name===p.split('/')[1]))throw Error(tr('Выберите папку с правом записи.'))
   const {members}=await api('ready-people',{path:p})
   if(!active(host,user))return
   if(!members?.length){
    host.innerHTML=folder(p)+notice(tr('У других участников пока нет доступа к этой папке.'))+'<button type="button" class="outline">'+tr('Выбрать другую папку')+'</button>'
    host.querySelector('button').onclick=()=>pick()
    return
   }
   const head=folder(p)+note('info',tr('В ZIP войдёт текущая версия папки. Изменения после подготовки архива в нём не появятся.'))
   const days='<label class="dl-days">'+tr('Срок доступа')+'<select name="days"><option value="1">'+tr('1 день')+'</option><option value="7" selected>'+tr('7 дней')+'</option><option value="30">'+tr('30 дней')+'</option></select></label>'
   const people='<div class="dl-pick-head"><strong>'+tr('Получатели')+' <span id="dl-count"></span></strong><button type="button" class="flat" id="dl-all"></button></div>'+
    (members.length>6?'<input type="search" id="dl-filter" placeholder="'+tr('Найти участника')+'" aria-label="'+tr('Найти участника')+'">':'')+
    '<div class="dl-pick">'+members.map((m,i)=>'<label><input type="checkbox" value="'+i+'"'+(members.length===1?' checked':'')+'><span>'+esc(m)+'</span></label>').join('')+'</div>'
   modal(tr('Отправить сборку'),head+people+days,tr('Отправить'),async values=>{
    const chosen=checks.filter(c=>c.checked).map(c=>members[c.value])
    if(!chosen.length||chosen.length>200)throw Error(tr('Выберите от 1 до 200 получателей.'))
    const inputs=box.closest('form').querySelectorAll('input,select,#dl-all')
    inputs.forEach(c=>c.disabled=true)
    try{await api('delivery-create',{path:p,members:chosen,days:Number(values.days)})}
    finally{if(active(box,user)){inputs.forEach(c=>c.disabled=false);count()}}
    if(me?.username!==user)return
    if(active(box,user))dlg.close()
    toast(tr('Сервер готовит архив. Ход отправки виден в Delivery.'))
    if(!dlg.open&&id===seq)await next()
   })
   const box=$('.dl-pick'),checks=[...box.querySelectorAll('input')],all=$('#dl-all'),id=seq
   const visible=()=>checks.filter(c=>!c.parentElement.hidden)
   function count(){
    const n=checks.filter(c=>c.checked).length
    $('#dl-count').textContent='· '+n
    const list=visible()
    all.disabled=!list.length
    all.textContent=list.every(c=>c.checked)?tr('Снять выбор'):tr('Выбрать всех')
    $('dialog [type=submit]').disabled=!n||n>200
    $('dialog [role=alert]').textContent=n>200?tr('Выберите от 1 до 200 получателей.'):''
   }
   all.onclick=()=>{
    const list=visible(),checked=!list.every(c=>c.checked)
    for(const c of list)c.checked=checked
    count()
   }
   const filter=$('#dl-filter')
   if(filter){
    filter.oninput=()=>{
     const q=filter.value.trim().toLocaleLowerCase()
     for(const c of checks)c.parentElement.hidden=!members[c.value].toLocaleLowerCase().includes(q)
     count()
    }
    filter.onkeydown=e=>{if(e.key==='Enter')e.preventDefault()}
   }
   box.onchange=count
   count()
  }catch(e){if(active(host,user))host.textContent=e.message;else if(me?.username===user)showError(e)}
 }

 const stages=()=>({preparing:tr('Подготовка архива'),ready:tr('Доступно'),failed:tr('Ошибка подготовки'),revoked:tr('Отозвано'),expired:tr('Срок истёк')})
 const incoming=v=>v.sender!==me.username
 const member=v=>v.recipients.find(r=>r.username===me.username)
 const receipt=r=>r?.confirmed?tr('Получение подтверждено'):r?.downloaded?tr('Скачано'):r?.transferred?tr('Скачивается'):tr('Доступно')
 function progress(r,v){
  if(!r?.transferred||r.revoked||r.downloaded||!v.size||v.status!=='ready')return ''
  return '<small>'+size(r.transferred)+' '+tr('из')+' '+size(v.size)+'</small><progress max="'+Number(v.size)+'" value="'+Number(r.transferred)+'" aria-label="'+tr('Скачивается')+'"></progress>'
 }
 function recipients(v){
  return v.recipients.map(r=>'<div class="dl-recipient"><strong>'+esc(r.username)+'</strong><div>'+
   (r.confirmed?'<small>'+tr('Скачано')+' · '+stamp(r.downloaded)+'</small>':'')+
   '<span class="'+(r.confirmed?'dl-good':'')+'">'+(r.confirmed?icon('check-check'):'')+(r.revoked&&!r.downloaded?tr('Доступ закрыт'):!r.downloaded&&v.status!=='ready'?stages()[v.status]:receipt(r))+'</span>'+
   (r.confirmed||r.downloaded?'<small>'+stamp(r.confirmed||r.downloaded)+'</small>':progress(r,v))+'</div></div>').join('')
 }

 function details(v){
  const summary=folder(v.path)+'<div class="dl-timing"><small>'+tr('Создано')+' · '+stamp(v.created)+'</small><small>'+tr('До')+' '+stamp(v.expires)+'</small></div>'
  const sent=incoming(v)?'':'<h3>'+tr('Получатели')+'</h3><div id="dl-watch" data-id="'+esc(v.id)+'">'+recipients(v)+'</div>'
  const files=v.status==='ready'?'<div class="dl-hash"><strong>'+tr('SHA-256 архива')+'</strong><code>'+esc(v.sha256)+'</code></div>'+
   '<button type="button" class="flat" id="dl-list">'+icon('list')+tr('Состав архива')+' · '+Number(v.files)+'</button><div id="dl-manifest"></div>':''
  modal(v.name,summary+files+sent)
  if(!files)return
  const user=me.username,list=$('#dl-list'),box=$('#dl-manifest')
  list.onclick=async()=>{
   list.disabled=true
   try{
    const result=await api('delivery-manifest?id='+encodeURIComponent(v.id))
    if(!active(box,user))return
    const files=result.files||[]
    let index=0
    list.remove()
    box.innerHTML='<h3>'+tr('Состав архива')+' · '+files.length+'</h3><button type="button" class="outline">'+tr('Показать ещё')+'</button>'
    const more=box.querySelector('button')
    function append(){
     for(const f of files.slice(index,index+50)){
      more.insertAdjacentHTML('beforebegin','<div class="dl-file"><strong>'+esc(f.path)+'</strong><small>'+size(f.size)+'</small><code>'+esc(f.sha256)+'</code></div>')
     }
     index+=50
     if(index>=files.length)more.remove()
    }
    more.onclick=append
    append()
   }catch(e){if(active(box,user)){list.disabled=false;box.textContent=e.message}}
  }
 }

 const command=(name,i,text,style='outline')=>'<button type="button" class="'+style+'" data-dl="'+name+'" aria-label="'+esc(text)+'" title="'+esc(text)+'">'+icon(i)+(style==='square'?'':esc(text))+'</button>'
 function summary(v){
  const n=v.recipients.length,confirmed=v.recipients.filter(r=>r.confirmed).length,complete=v.recipients.filter(r=>r.downloaded).length
  return '<span class="'+(confirmed===n?'dl-good':'')+'">'+icon('check-check')+tr('Подтвердили')+' '+confirmed+' / '+n+'</span>'+
   '<small>'+tr('Скачали')+' '+complete+' / '+n+'</small>'
 }
 function row(v){
  const inbox=incoming(v),mine=member(v),ready=v.status==='ready'
  const state=ready?(inbox?'<span class="'+(mine?.confirmed?'dl-good':'')+'">'+icon(mine?.confirmed?'check-check':'arrow-down-to-line')+receipt(mine)+'</span>'+progress(mine,v):summary(v)):
   '<span class="'+(v.status==='failed'?'dl-bad':'')+'">'+icon(v.status==='preparing'?'clock-3':'circle-alert')+esc(stages()[v.status])+'</span>'
  const people=inbox?tr('От')+' '+v.sender:v.recipients.slice(0,2).map(r=>r.username).join(', ')+(v.recipients.length>2?' +'+(v.recipients.length-2):'')
  const details=command('details','info',tr('Подробнее'),'square')
  const download='<a class="'+(mine?.downloaded?'outline':'primary')+'" download href="/_space/api/delivery-download?id='+encodeURIComponent(v.id)+'">'+icon('download')+tr('Скачать ZIP')+'</a>'
  const confirm=mine?.downloaded&&!mine.confirmed?command('confirm','check',tr('Подтвердить'),'primary'):''
  const revoke=!inbox&&(ready||v.status==='preparing')?command('revoke','x',tr('Отозвать')):''
  return '<article class="dl-row" data-id="'+esc(v.id)+'"><button type="button" data-dl="details" class="dl-name"><span>'+icon('file-archive')+'</span><span><strong>'+esc(v.name)+'</strong><small>'+esc(people)+' · '+stamp(v.created)+'</small></span></button>'+
   '<div class="dl-size">'+(ready?'<strong>'+size(v.size)+' · '+tr('Файлов')+' '+Number(v.files)+'</strong>':'')+'<small>'+tr('До')+' '+stamp(v.expires)+'</small></div>'+
   '<div class="dl-state">'+state+'</div><div class="dl-actions">'+(inbox&&ready?download+confirm:revoke)+details+'</div></article>'
 }

 function changed(before,after){
  return before.length!==after.length||after.some((v,i)=>{
   const prev=before[i]
   if(v.id!==prev.id||v.status!==prev.status||v.recipients.length!==prev.recipients.length)return true
   return v.recipients.some((r,j)=>{
    const old=prev.recipients[j]
    return r.username!==old.username||r.transferred!==old.transferred||r.confirmed!==old.confirmed||r.downloaded!==old.downloaded||r.revoked!==old.revoked
   })
  })
 }

 async function mount(host,id,hash){
  const sent=hash!=='delivery',search=$('.find input'),live=()=>seq===id&&me&&mode==='delivery'
  const path=hash.startsWith('delivery=')?decodeURIComponent(hash.slice(9)):''
  if(path)history.replaceState(null,'',SpaceLang.route()+'#delivery/sent')
  const send=writableRoots().length?command('new','folder-up',tr('Отправить сборку'),'primary'):''
  host.innerHTML=title('Veldisk Delivery',send)+'<section class="dl-main"><div class="dl-tabs">'+
   '<a href="#delivery" '+(sent?'':'aria-current="page"')+'>'+tr('Входящие')+' <span></span></a>'+
   '<a href="#delivery/sent" '+(sent?'aria-current="page"':'')+'>'+tr('Отправленные')+' <span></span></a></div>'+
   '<div id="dl-rows">'+notice(tr('Загрузка…'))+'</div></section>'
  const rows=$('#dl-rows'),tabs=host.querySelectorAll('.dl-tabs span')
  let items=[],fastUntil=0
  function draw(){
   const q=search.value.trim().toLowerCase()
   const list=items.filter(v=>incoming(v)!==sent&&[v.path,v.name,v.sender,...v.recipients.map(r=>r.username)].some(s=>s?.toLowerCase().includes(q)))
   tabs[0].textContent=items.filter(incoming).length
   tabs[1].textContent=items.length-Number(tabs[0].textContent)
   rows.innerHTML=list.length?list.map(row).join(''):(q?empty('search',tr('Ничего не найдено'),tr('Попробуйте другой запрос.')):sent?
    empty('folder-up',tr('Здесь будут отправленные сборки'),tr('Выберите папку и участников. Здесь будет видно, кто скачал архив и подтвердил получение.')):
    empty('inbox',tr('Пока нет входящих сборок'),tr('Когда вам отправят папку, здесь появится ZIP для скачивания.')))
   if(!sent&&!SpaceLang.desktop&&list.some(v=>v.status==='ready'))rows.insertAdjacentHTML('beforeend',note('info',tr('Если скачивание прервётся, продолжите его в загрузках браузера. Подтвердите получение после проверки архива.')))
  }
  function schedule(){
   clearTimeout(poll)
   if(!live())return
   const frequent=!document.hidden&&(Date.now()<fastUntil||$('#dl-watch')||items.some(v=>v.status==='preparing'))
   poll=setTimeout(refresh,frequent?3000:15000)
  }
  async function refresh(){
   if(!live())return
   if(document.hidden||dlg.open&&!$('#dl-watch'))return schedule()
   try{
    const data=await api('deliveries')
    if(!live())return
    Inbox.refresh()
    const fresh=data.items||[]
    if(changed(items,fresh)){
     const watch=$('#dl-watch')
     if(watch){
      const updated=fresh.find(v=>v.id===watch.dataset.id)
      if(!updated)dlg.close()
      else if(items.find(v=>v.id===updated.id)?.status!==updated.status)details(updated)
      else watch.innerHTML=recipients(updated)
     }
     items=fresh
     draw()
    }
   }catch{}finally{if(live())schedule()}
  }
  host.onclick=e=>{
   if(!live())return
   if(e.target.closest('a[download]')){
    fastUntil=Date.now()+120000
    schedule()
    return
   }
   const b=e.target.closest('[data-dl]')
   if(!b)return
   if(b.dataset.dl==='new')return pick()
   const v=items.find(v=>v.id===b.closest('article').dataset.id)
   if(!v)return
   if(b.dataset.dl==='details'){details(v);schedule();return}
   if(b.dataset.dl==='confirm')modal(tr('Подтвердить получение?'),folder(v.name)+notice(tr('Отправитель увидит, что вы получили и проверили архив.')),tr('Подтвердить'),()=>done('delivery-confirm',{id:v.id}))
   if(b.dataset.dl==='revoke')confirmAct(tr('Отозвать сборку?'),v.name+' · '+tr('Новые скачивания станут недоступны. Уже скачанные копии останутся у получателей.'),tr('Отозвать'),'delivery-revoke',{id:v.id})
  }
  search.oninput=draw
  const data=await api('deliveries')
  if(!live())return
  items=data.items||[]
  draw()
  schedule()
  if(path)await compose(path)
 }
 return {reset,route,button,compose,mount}
})()
