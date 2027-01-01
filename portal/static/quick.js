'use strict'
const $=s=>document.querySelector(s)
const id=location.hash.slice(1)
let timer
const symbol=(el,name)=>$(el+' use').setAttribute('href','/space/icons.svg#'+name)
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
 return n.toLocaleString(SpaceLang.locale,{maximumFractionDigits:1})+' '+[tr('Б'),tr('КиБ'),tr('МиБ'),tr('ГиБ'),tr('ТиБ')][i]
}
async function post(route,body){
 const res=await fetch('/_space/api/'+route,{method:'POST',headers:{'X-Space-Language':SpaceLang.locale,'X-Space':'1','Content-Type':'application/json'},cache:'no-store',body:JSON.stringify(body)})
 const data=await res.json()
 if(!res.ok)throw {status:res.status,message:data.error}
 return data
}
const gone=()=>view('','link-2-off',tr('Ссылка недоступна'),tr('Срок истёк, отправку отменили или файл изменился. Попросите отправителя создать новую ссылку.'))
async function check(){
 clearTimeout(timer)
 if(!/^[a-f0-9]{64}$/.test(id)){gone();return}
 $('#retry').disabled=true
 try{
  const x=await post('quick-status',{id})
  if(x.ready){
   $('#download').href='/_space/api/quick-download?id='+id
   $('#expiry').textContent=tr('Ссылка действует до')+' '+new Date(x.expiresAt).toLocaleString(SpaceLang.locale,{day:'numeric',month:'long',hour:'2-digit',minute:'2-digit'})
   view('download','file',x.name,size(x.size)+' '+tr('· Отправитель')+' '+x.creator)
   return
  }
  view('pending','cloud-upload',x.name,x.publishing?tr('Сервер завершает сохранение файла.'):x.creator+' '+tr('загружает файл. Когда он будет готов, здесь появится кнопка скачивания.'))
  const bar=$('#pending progress')
  if(x.size>0){bar.max=x.size;bar.value=x.offset}
  else bar.removeAttribute('value')
  $('#caption span').textContent=size(x.offset)+(x.size>0?' '+tr('из')+' '+size(x.size):' '+tr('загружено'))
  $('#caption strong').textContent=x.size>0?Math.floor(x.offset*100/x.size)+'%':''
  timer=setTimeout(check,document.hidden?12000:3000)
 }catch(e){
  if(e.status===401||e.status===403){
   const denied=e.status===403
   view('signin','lock-keyhole',denied?tr('Нет доступа к файлу'):tr('Войдите в Veldisk'),denied?tr('Попросите владельца открыть доступ к папке или войдите под другим логином.'):tr('Используйте аккаунт, которому открыт доступ к папке.'))
  }else if(e.status===410||e.status===404){gone()}
  else view('retry','cloud',tr('Не удалось проверить ссылку'),e.status?e.message:tr('Проверьте соединение и повторите попытку.'))
 }finally{$('#retry').disabled=false}
}
$('#signin').onsubmit=async e=>{
 e.preventDefault()
 const form=e.currentTarget,button=$('#signin button')
 button.disabled=true;$('#error').textContent=''
 try{await post('login',Object.fromEntries(new FormData(form)));form.reset();await check()}
 catch(err){$('#error').textContent=err.status?err.message:tr('Нет ответа от сервера.')}
 finally{button.disabled=false}
}
$('#retry').onclick=check
addEventListener('hashchange',()=>location.reload())
check()
