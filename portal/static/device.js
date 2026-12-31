window.connectWindows=function(){location.href='space-drive://connect/'+location.host}
;(async function(){
if(!document.querySelector('#device-page'))return
const s=document.querySelector('#screen'),err=document.querySelector('#err')
const id=location.hash.slice(1)
document.querySelector('#host').textContent=location.host
async function api(action,data){
 const r=await fetch('/_space/api/'+action,{method:data?'POST':'GET',headers:{'X-Space':'1','Content-Type':'application/json'},body:data?JSON.stringify(data):undefined,cache:'no-store'})
 const value=await r.json()
 if(r.status===428&&action==='login')SpaceMFA.prompt(s.querySelector('form'))
 if(!r.ok)throw Object.assign(new Error(value.error||'Повторите попытку.'),{status:r.status})
 return value
}
function form(fn){
 const el=s.querySelector('form')
 el.onsubmit=async e=>{e.preventDefault();const button=el.querySelector('button');button.disabled=true;err.textContent=''
 try{await fn(Object.fromEntries(new FormData(el)))}catch(e){err.textContent=e.message}finally{button.disabled=false}}
 el.querySelector('input').focus()
}
function login(){
 s.innerHTML='<h1>Войдите в Space</h1><p>Используйте аккаунт, которому доступна нужная папка.</p><form><label>Логин<input name="username" required autocomplete="username"></label><label>Пароль<input type="password" name="password" required autocomplete="current-password"></label><button>Продолжить</button></form>'
 form(async data=>{await api('login',data);await render()})
}
async function render(){
 let info
 try{info=await api('devices')}catch(e){if(e.status===401){login();return}throw e}
 if(id){
 if(!/^[a-f0-9]{64}$/.test(id))throw Error('Ссылка повреждена. Начните подключение в программе Space.')
 s.innerHTML='<h1>Подключить этот ПК</h1><p>Введите код из окна приложения Space на этом компьютере. Подключайте только свой ПК. Он получит доступ ко всем папкам аккаунта <strong></strong>.</p><form><label>Код из 6 цифр<input id="digits" autocomplete="off" name="code" inputmode="numeric" pattern="[0-9]{6}" maxlength="6" required placeholder="000000"></label><button>Подключить диск</button></form>'
 s.querySelector('strong').textContent=info.username
 form(async data=>{
 await api('device-approve',{id,code:data.code})
 history.replaceState(null,'','/space/connect.html')
 s.innerHTML='<h1>Подключение разрешено</h1><p>Вернитесь в Space. Если Windows запросит установку WinFsp, подтвердите её для подключения диска.</p><a href="/space/connect.html">Управлять устройствами →</a>'
 })
 return
 }
 s.innerHTML='<h1>Устройства</h1><p>Здесь видны ПК, подключённые через браузер. Отключение остановит новые запросы этого устройства. Ранее скачанные файлы могут остаться на ПК.</p>'
 if(!info.items.length)s.insertAdjacentHTML('beforeend','<p>Пока нет подключённых ПК.</p>')
 for(const d of info.items){
 const row=document.createElement('article'),label=document.createElement('span'),btn=document.createElement('button')
 label.textContent='ПК · '+d.id.slice(0,6)+' · '+new Date(d.created).toLocaleString('ru-RU',{dateStyle:'short',timeStyle:'short'})
 btn.textContent='Отключить'
 btn.onclick=async()=>{if(!confirm('Отключить этот ПК от диска?'))return
 try{await api('device-revoke',{id:d.id});await render()}catch(e){err.textContent=e.message}}
 row.append(label,btn);s.append(row)
 }
 s.insertAdjacentHTML('beforeend','<a href="/space/Space.exe">Скачать для Windows ↓</a>')
}
try{await render()}catch(e){s.innerHTML='<h1>Подключение не завершено</h1>';err.textContent=e.message}
})()
