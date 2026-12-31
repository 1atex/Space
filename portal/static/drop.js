'use strict'
const $=s=>document.querySelector(s), token=location.hash.slice(1)
let busy=false, limit=0, queue=[], closed=false
function theme(value){
 document.documentElement.dataset.theme=value
 $('#theme use').setAttribute('href','/space/icons.svg#'+(value==='light'?'moon':'sun'))
}
try{theme(localStorage.theme==='light'?'light':'dark')}catch{}
$('#theme').onclick=()=>{
 theme(document.documentElement.dataset.theme==='dark'?'light':'dark')
 try{localStorage.theme=document.documentElement.dataset.theme}catch{}
}
function size(n){
 let i=0
 while(n>=1024&&i<4){i++;n/=1024}
 return n.toLocaleString(SpaceLang.locale,{maximumFractionDigits:1})+' '+[tr('Б'),tr('КиБ'),tr('МиБ'),tr('ГиБ'),tr('ТиБ')][i]
}
function wait(ms){return new Promise(resolve=>setTimeout(resolve,ms))}
async function request(op,body,job){
 const part=op==='part'
 const headers={'X-Space-Language':SpaceLang.locale,'X-Space':'1','X-Space-Drop':token,'Content-Type':part?'application/octet-stream':'application/json'}
 if(job?.id)headers['X-Space-Upload']=job.id
 if(part)headers['X-Space-Offset']=String(job.at)
 const ctl=new AbortController(),timeout=setTimeout(()=>ctl.abort(),part?180000:20000)
 if(job)job.ctl=ctl
 try{
  const res=await fetch('/_space/api/inbox/'+op,{method:'POST',headers,body:part?body:JSON.stringify(body||{}),
    cache:'no-store',credentials:'omit',signal:ctl.signal,redirect:'error',referrerPolicy:'no-referrer'})
  const result=await res.json()
  if(!res.ok)throw {status:res.status,message:result.error}
  return result
 }finally{clearTimeout(timeout);if(job)job.ctl=null}
}
function end(msg){
 closed=true
 $('#heading').textContent=tr('Приём закрыт')
 $('#info').textContent=msg
 $('#pick').hidden=$('#send').hidden=$('#guard').hidden=true
}
async function inspect(){
 if(!/^[a-f0-9]{64}$/.test(token)){end(tr('Попросите новую ссылку.'));return}
 try{
  const data=await request('inspect')
  limit=data.quotaBytes
  $('#recipient span').textContent=data.name
  $('#recipient').hidden=$('#files').hidden=$('#guard').hidden=false
  $('#heading').textContent=tr('Сдать файлы')
  $('#info').textContent=tr('Ссылка до')+' '+new Date(data.expiresAt).toLocaleString(SpaceLang.locale,{day:'numeric',month:'long',hour:'2-digit',minute:'2-digit'})+' '+tr('· Общий лимит')+' '+size(limit)
 }catch(e){
  if(e.status===410)end(e.message)
  else{$('#heading').textContent=tr('Нет соединения');$('#info').textContent=tr('Проверьте интернет и обновите страницу.')}
 }
}
function refresh(){
 const left=queue.filter(x=>!x.done), sum=left.reduce((v,j)=>v+j.file.size,0)
 $('#action').hidden=!queue.length
 $('#send').disabled=busy
 $('#send').hidden=closed||!left.length
 $('#send').textContent=busy?tr('Отправка…'):left.some(j=>j.failed)?tr('Повторить'):tr('Отправить')
 $('#count').textContent=busy?tr('Отправлено')+' '+queue.filter(j=>j.done).length+' '+tr('из')+' '+queue.length:left.length?tr('Выбрано')+' '+left.length+' · '+size(sum):tr('Все файлы отправлены')
 $('#pick').hidden=busy||closed
}
function symbol(el,id){el.setAttribute('href','/space/icons.svg#'+id)}
function add(files){
 if(busy||closed)return
 $('#issue').textContent=''
 for(const file of files){
  if(queue.length>=500){$('#issue').textContent=tr('Выберите до 500 файлов за раз.');break}
  if(file.size>limit){$('#issue').textContent=tr('Файл «')+file.name+tr('» превышает лимит ссылки.');continue}
  const li=document.createElement('li')
  li.innerHTML='<svg class="icon" aria-hidden="true"><use/></svg><div><strong></strong><small></small><progress hidden></progress></div><button class="square"><svg class="icon" aria-hidden="true"><use/></svg></button>'
  const first=li.querySelector('use'),item=li.querySelector('strong'),text=li.querySelector('small'),bar=li.querySelector('progress'),btn=li.querySelector('button')
  symbol(first,'file');symbol(btn.querySelector('use'),'x')
  item.textContent=file.name;item.title=file.name
  text.textContent=size(file.size)
  btn.setAttribute('aria-label',tr('Убрать')+' '+file.name)
  const job={li,text,btn,bar,first,file,at:0,done:false,id:'',removed:false}
  btn.onclick=async()=>{
   if(job.final)return
   job.removed=true
   job.ctl?.abort()
   li.remove()
   queue=queue.filter(j=>j!==job);refresh()
   if(job.id&&!job.done)try{await request('cancel',{},job)}catch{}
  }
  queue.push(job);$('#pendingFiles').append(li)
 }
 refresh()
}
async function retry(job,op,payload){
 for(let attempt=0;;attempt++){
  if(job.removed||closed)throw {}
  try{return await request(op,payload,job)}catch(e){
   if(job.removed||attempt>=4||e.status&&e.status!==429&&e.status!==503)throw e
   job.text.textContent=tr('Восстанавливаем соединение…')
   await wait(1000*2**attempt)
  }
 }
}
async function send(job){
 const {file,li,bar,text,first,btn}=job
 li.className='';job.failed=false
 text.textContent=tr('Подготовка…')
 try{
  if(!job.id){
   const data=await request('start',{name:file.name,size:file.size},job)
   job.id=data.upload
  }
  bar.hidden=false
  bar.max=Math.max(file.size,1)
  while(job.at<file.size){
   const end=Math.min(job.at+2*1024*1024,file.size)
   text.textContent=size(job.at)+' '+tr('из')+' '+size(file.size)+' · '+Math.floor(job.at*100/file.size)+'%'
   const x=await retry(job,'part',file.slice(job.at,end))
   if(x.offset!==end)throw {}
   bar.value=job.at=x.offset
  }
  job.final=true
  btn.hidden=true
  text.textContent=tr('Сохраняем файл…')
  bar.removeAttribute('value')
  while(!(await retry(job,'finish',{})).done)await wait(1400)
  job.done=true;li.className='done';bar.hidden=true
  symbol(first,'circle-check');text.textContent=tr('Отправлено ·')+' '+size(file.size)
 }catch(e){
  if(job.removed)return
  if(e.status===410){
   try{await request('inspect');job.id='';job.at=0}
   catch{end(tr('Срок ссылки истёк или организатор остановил приём.'))}
  }
  if(e.status===502){job.id='';job.at=0}
  if(!job.id)job.final=false
  btn.hidden=!!job.final
  bar.hidden=true;li.className='failed';job.failed=true
  text.textContent=e.status===410&&!closed?tr('Сеанс истёк. Повторите отправку.'):e.status?e.message:tr('Соединение прервалось. Повторите отправку.')
 }
}
$('#send').onclick=async()=>{
 if(busy||closed)return
 busy=true;refresh()
 try{for(const job of [...queue])if(!closed&&!job.done&&!job.removed){await send(job);refresh()}}
 finally{busy=false;refresh()}
}
$('#pick').onclick=()=>$('#picker').click()
$('#picker').onchange=e=>{add(e.target.files);e.target.value=''}
const zone=$('#pick')
zone.ondragover=e=>{e.preventDefault();zone.classList.add('over')}
zone.ondragleave=()=>zone.classList.remove('over')
window.addEventListener('dragover',e=>e.preventDefault())
window.addEventListener('drop',e=>{e.preventDefault();zone.classList.remove('over');add(e.dataTransfer.files)})
window.addEventListener('beforeunload',e=>{if(busy){e.preventDefault();e.returnValue=''}})
window.addEventListener('space-language-change',e=>{
 if(busy){e.preventDefault();alert(tr('Завершите отправку, прежде чем менять язык.'))}
 else if(queue.some(job=>!job.done)&&!confirm(tr('В очереди есть файлы. Сменить язык и очистить выбор?')))e.preventDefault()
})
window.addEventListener('hashchange',()=>location.reload())
inspect()
