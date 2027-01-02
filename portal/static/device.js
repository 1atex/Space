window.connectWindows=function(){if(!SpaceLang.desktop)location.href='space-drive://connect/'+location.host}
;(async function(){
if(!document.querySelector('#device-page'))return
for(const link of document.querySelectorAll('#device-page a[href="/space/"]'))link.href=SpaceLang.route()
const s=document.querySelector('#screen'),err=document.querySelector('#err')
const id=location.hash.slice(1)
document.querySelector('#host').textContent=location.host
async function api(action,data){
 const r=await fetch('/_space/api/'+action,{method:data?'POST':'GET',headers:{'X-Space-Language':SpaceLang.locale,'X-Space':'1','Content-Type':'application/json'},body:data?JSON.stringify(data):undefined,cache:'no-store'})
 const value=await r.json()
 if(r.status===428&&action==='login')SpaceMFA.prompt(s.querySelector('form'))
 if(!r.ok)throw Object.assign(new Error(value.error||tr('Повторите попытку.')),{status:r.status})
 return value
}
function form(fn){
 const el=s.querySelector('form')
 el.onsubmit=async e=>{e.preventDefault();const button=el.querySelector('button');button.disabled=true;err.textContent=''
 try{await fn(Object.fromEntries(new FormData(el)))}catch(e){err.textContent=e.message}finally{button.disabled=false}}
 el.querySelector('input').focus()
}
function login(){
 s.innerHTML='<h1>'+tr('Войдите в Veldisk')+'</h1><p>'+tr('Используйте аккаунт, которому доступна нужная папка.')+'</p><form><label>'+tr('Логин')+'<input name="username" required autocomplete="username"></label><label>'+tr('Пароль')+'<input type="password" name="password" required autocomplete="current-password"></label><label class="remember"><input type="checkbox" name="remember" value="yes"'+(SpaceLang.desktop?' checked':'')+'>'+tr('Запомнить меня на 30 дней')+'</label><button>'+tr('Продолжить')+'</button></form>'
 form(async data=>{await api('login',data);await render()})
}
async function render(){
 let info
 try{info=await api('devices')}catch(e){if(e.status===401){login();return}throw e}
 if(id){
 if(!/^[a-f0-9]{64}$/.test(id))throw Error(tr('Ссылка повреждена. Начните подключение в программе Veldisk.'))
 s.innerHTML='<h1>'+tr('Подключить этот ПК')+'</h1><p>'+tr('Введите код из окна приложения Veldisk на этом компьютере. Подключайте только свой ПК. Он получит доступ ко всем папкам аккаунта')+' <strong></strong>.</p><form><label>'+tr('Код из 6 цифр')+'<input id="digits" autocomplete="off" name="code" inputmode="numeric" pattern="[0-9]{6}" maxlength="6" required placeholder="000000"></label><button>'+tr('Подключить диск')+'</button></form>'
 s.querySelector('strong').textContent=info.displayName||info.username
 form(async data=>{
 await api('device-approve',{id,code:data.code})
 history.replaceState(null,'',SpaceLang.route('connect.html'))
 s.innerHTML='<h1>'+tr('Подключение разрешено')+'</h1><p>'+tr('Вернитесь в Veldisk. Если Windows запросит установку WinFsp, подтвердите её для подключения диска.')+'</p><a href="'+SpaceLang.route('connect.html')+'">'+tr('Управлять устройствами →')+'</a>'
 })
 return
 }
 s.innerHTML='<h1>'+tr('Устройства')+'</h1><p>'+tr('Здесь видны ПК, подключённые через браузер. Отключение остановит новые запросы этого устройства. Ранее скачанные файлы могут остаться на ПК.')+'</p>'
 if(!info.items.length)s.insertAdjacentHTML('beforeend','<p>'+tr('Пока нет подключённых ПК.')+'</p>')
 for(const d of info.items){
 const row=document.createElement('article'),label=document.createElement('span'),btn=document.createElement('button')
 label.textContent=tr('ПК ·')+' '+d.id.slice(0,6)+' · '+new Date(d.created).toLocaleString(SpaceLang.locale,{dateStyle:'short',timeStyle:'short'})
 btn.textContent=tr('Отключить')
 btn.onclick=async()=>{if(!confirm(tr('Отключить этот ПК от диска?')))return
 try{await api('device-revoke',{id:d.id});await render()}catch(e){err.textContent=e.message}}
 row.append(label,btn);s.append(row)
 }
 if(!SpaceLang.desktop)s.insertAdjacentHTML('beforeend','<a href="/space/Space.exe">'+tr('Скачать для Windows ↓')+'</a>')
}
try{await render()}catch(e){s.innerHTML='<h1>'+tr('Подключение не завершено')+'</h1>';err.textContent=e.message}
})()
