'use strict'
;(()=> {
 const id=location.hash.slice(1), el=name=>document.getElementById(name)
 const form=el('download'), unlock=el('unlock'), notify=el('notify')
 let grant='',tick,watch=false,waiting=false,busy=false
 function size(n) {
  let i=0
  while(n>=1024&&i<4){i++;n/=1024}
  return n.toLocaleString(SpaceLang.locale,{maximumFractionDigits:2})+' '+[tr('Б'),tr('КиБ'),tr('МиБ'),tr('ГиБ'),tr('ТиБ')][i]
 }
 function state(label,file,description,hint=''){
  el('label').textContent=label
  el('file').textContent=file
  el('description').textContent=description
  el('hint').textContent=hint
  el('message').textContent=''
  el('progress').hidden=unlock.hidden=form.hidden=notify.hidden=true
 }
 function gone(){
  clearTimeout(tick)
  state(tr('Ссылка недоступна'),tr('Получение закрыто'),tr('Файл удалён, исчерпан лимит скачиваний или истёк срок ссылки.'))
 }
 async function update(password=''){
  if(busy)return
  busy=true;clearTimeout(tick)
  const controller=new AbortController(),time=setTimeout(()=>controller.abort(),15000)
  try{
   const r=await fetch('/_space/api/send/status',{method:'POST',credentials:'omit',cache:'no-store',redirect:'error',
    headers:{'X-Space-Language':SpaceLang.locale,'X-Space':'1','Content-Type':'application/json'},body:JSON.stringify({id,grant,password}),signal:controller.signal})
   if([400,403,404,410].includes(r.status))return gone()
   const result=await r.json()
   if(r.status===401||result.needsPassword){
    state(tr('Приватная передача'),tr('Файл защищён'),tr('Введите пароль, который передал отправитель.'))
    if(r.status===401)el('message').textContent=tr('Пароль не подошёл. Попробуйте ещё раз.')
    unlock.hidden=false;el('password').focus();return
   }
   if(!r.ok)throw Error(result.error||tr('Нет ответа от сервера'))
   grant=result.grant||''
   const item=result.item
   if(item.ready){
    const limit=item.limit?item.limit-item.downloads:null
    state(tr('Готов к скачиванию'),item.name,size(item.size),
     [item.expires?tr('До')+' '+new Date(item.expires).toLocaleString(SpaceLang.locale,{dateStyle:'short',timeStyle:'short'}):tr('Без срока'),
      limit===1?tr('Последнее скачивание'):limit?tr('Осталось скачиваний —')+' '+limit:''].filter(Boolean).join(' · '))
    form.elements.namedItem('id').value=id
    form.elements.namedItem('grant').value=grant
    form.hidden=false
    if(waiting&&watch){
     document.title=tr('Файл готов · Veldisk Drop')
     if('Notification'in window&&Notification.permission==='granted')try{
      const info=new Notification('Veldisk Drop',{body:tr('Файл готов к скачиванию.'),icon:'/space/orbit.svg'})
      info.onclick=()=>window.focus()
     }catch{}
    }
    waiting=false
    return true
   }else{
    state(tr('Передача идёт'),item.name,tr('Отправитель загружает файл'),watch?tr('Оставьте вкладку открытой. Мы сообщим, когда файл будет готов.'):tr('Скачивание станет доступно после завершения отправки.'))
    const ratio=item.size?item.offset/item.size:0
    el('bytes').textContent=size(item.offset)+' '+tr('из')+' '+size(item.size)
    el('percent').textContent=Math.floor(ratio*100)+'%'
    el('bar').value=ratio
    waiting=true;notify.hidden=watch;el('progress').hidden=false
    tick=setTimeout(()=>update(),3000)
   }
  }catch(e){
   el('message').textContent=tr('Не удалось обновить состояние. Повторим через несколько секунд.')
   tick=setTimeout(()=>update(),10000)
  }finally{clearTimeout(time);busy=false}
 }
 unlock.onsubmit=e=>{e.preventDefault();const p=el('password');update(p.value);p.value=''}
 notify.onclick=async()=>{
  watch=true;notify.hidden=true
  el('hint').textContent=tr('Оставьте вкладку открытой. Мы сообщим, когда файл будет готов.')
  if('Notification'in window&&Notification.permission==='default')try{await Notification.requestPermission()}catch{}
 }
 form.onsubmit=async e=>{
  e.preventDefault()
  const b=form.querySelector('button');b.disabled=true
  // The grant may have expired while the page was open. Check it before
  // handing off the response stream to the browser's download manager.
  if(!await update()){b.disabled=false;return}
  form.submit()
  el('message').textContent=tr('Загрузка началась. Проверьте скачивания в браузере.')
  setTimeout(()=>{b.disabled=false},5000)
 }
 window.addEventListener('hashchange',()=>location.reload())
 if(/^[a-f0-9]{64}$/.test(id))update()
 else gone()
})()
