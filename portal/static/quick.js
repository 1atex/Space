'use strict'
const $=s=>document.querySelector(s)
const id=location.hash.slice(1)
let timer
const symbol=(el,name)=>$(el+' use').setAttribute('href','/space/icons.svg#'+name)
function theme(mode){
 document.documentElement.dataset.theme=mode
 symbol('#theme',mode==='dark'?'sun':'moon')
}
try{theme(localStorage.theme==='light'?'light':'dark')}catch{}
$('#theme').onclick=()=>{
 theme(document.documentElement.dataset.theme==='dark'?'light':'dark')
 try{localStorage.theme=document.documentElement.dataset.theme}catch{}
}
function view(state,icon,title,note){
 symbol('#flag',icon)
 if($('#title').textContent!==title)$('#title').textContent=title
 if($('#note').textContent!==note)$('#note').textContent=note
 for(const x of ['signin','pending','download','retry'])$('#'+x).hidden=x!==state
 $('#expiry').hidden=state!=='download'
}
function size(n){
 let i=0
 while(n>=1024&&i<4){i++;n/=1024}
 return n.toLocaleString('ru',{maximumFractionDigits:1})+' '+['Б','КиБ','МиБ','ГиБ','ТиБ'][i]
}
async function post(route,body){
 const res=await fetch('/_space/api/'+route,{method:'POST',headers:{'X-Space':'1','Content-Type':'application/json'},cache:'no-store',body:JSON.stringify(body)})
 const data=await res.json()
 if(!res.ok)throw {status:res.status,message:data.error}
 return data
}
const gone=()=>view('','link-2-off','Ссылка недоступна','Срок истёк, отправку отменили или файл изменился. Попросите отправителя создать новую ссылку.')
async function check(){
 clearTimeout(timer)
 if(!/^[a-f0-9]{64}$/.test(id)){gone();return}
 $('#retry').disabled=true
 try{
  const x=await post('quick-status',{id})
  if(x.ready){
   $('#download').href='/_space/api/quick-download?id='+id
   $('#expiry').textContent='Ссылка действует до '+new Date(x.expiresAt).toLocaleString('ru',{day:'numeric',month:'long',hour:'2-digit',minute:'2-digit'})
   view('download','file',x.name,size(x.size)+' · Отправитель '+x.creator)
   return
  }
  view('pending','cloud-upload',x.name,x.publishing?'Сервер завершает сохранение файла.':x.creator+' загружает файл. Когда он будет готов, здесь появится кнопка скачивания.')
  const bar=$('#pending progress')
  if(x.size>0){bar.max=x.size;bar.value=x.offset}
  else bar.removeAttribute('value')
  $('#caption span').textContent=size(x.offset)+(x.size>0?' из '+size(x.size):' загружено')
  $('#caption strong').textContent=x.size>0?Math.floor(x.offset*100/x.size)+'%':''
  timer=setTimeout(check,document.hidden?12000:3000)
 }catch(e){
  if(e.status===401||e.status===403){
   const denied=e.status===403
   view('signin','lock-keyhole',denied?'Нет доступа к файлу':'Войдите в Space',denied?'Попросите владельца открыть доступ к папке или войдите под другим логином.':'Используйте аккаунт, которому открыт доступ к папке.')
  }else if(e.status===410||e.status===404){gone()}
  else view('retry','cloud','Не удалось проверить ссылку',e.status?e.message:'Проверьте соединение и повторите попытку.')
 }finally{$('#retry').disabled=false}
}
$('#signin').onsubmit=async e=>{
 e.preventDefault()
 const form=e.currentTarget,button=$('#signin button')
 button.disabled=true;$('#error').textContent=''
 try{await post('login',Object.fromEntries(new FormData(form)));form.reset();await check()}
 catch(err){$('#error').textContent=err.status?err.message:'Нет ответа от сервера.'}
 finally{button.disabled=false}
}
$('#retry').onclick=check
addEventListener('hashchange',()=>location.reload())
check()
