'use strict'
const get=id=>document.getElementById(id)
const warning=document.querySelector('[role=alert]')
const exitLink=document.querySelector('.back')
let setup, logo='', pending=false
get('host').textContent=location.host

function step(n){
 document.querySelectorAll('li').forEach((el,i)=>{
  if(i===n)el.setAttribute('aria-current','step')
  else el.removeAttribute('aria-current')
 })
 document.querySelectorAll('section').forEach((el,i)=>el.hidden=i!==n)
 document.querySelector('section:not([hidden]) input:not([readonly]):not([hidden]),section:not([hidden]) select')?.focus()
 if(n>=2){
  exitLink.textContent=tr('Открыть диск')
  document.querySelector('.language-switch').hidden=true
 }
}

async function post(operation,body){
 const res=await fetch('/_space/api/'+operation,{
  method:'POST',headers:{'X-Space':'1','X-Space-Language':SpaceLang.locale,'Content-Type':'application/json'},
  body:JSON.stringify(body),redirect:'error'
 })
 const data=await res.json()
 if(!res.ok){
  if(operation.startsWith('setup')&&res.status===403){
   step(0)
   throw Error(tr('Код недействителен, уже использован или истёк.'))
  }
  if(operation==='setup'&&res.status===400)throw Error(tr('Проверьте название облака, логотип и пароль.'))
  throw Error(data.error||tr('Запрос не выполнен'))
 }
 return data
}

function bind(id,run){
 const form=get(id)
 form.onsubmit=async event=>{
  event.preventDefault()
  if(pending)return
  pending=true
  warning.textContent=''
  const button=form.querySelector('button[type=submit]')
  button.disabled=true
  try{await run()}catch(e){warning.textContent=e.message}
  finally{pending=false;button.disabled=false}
 }
}

bind('check',async()=>{
 setup=await post('setup-check',{code:get('code').value.trim()})
 get('owner').value=setup.username
 get('folder-name').value=setup.folderId==='common'?tr('Общая'):setup.name
 get('gib').value=setup.gib
 step(1)
})

get('pick').onclick=()=>get('picture').click()
get('picture').onchange=async event=>{
 const file=event.target.files[0]
 if(!file)return
 const button=get('activate').querySelector('[type=submit]')
 button.disabled=true
 warning.textContent=''
 try{
  if(!['image/png','image/jpeg','image/webp'].includes(file.type)||file.size>2*1024*1024)throw Error()
  const img=await createImageBitmap(file)
  const canvas=document.createElement('canvas')
  canvas.width=canvas.height=64
  const factor=64/Math.max(img.width,img.height)
  const w=img.width*factor,h=img.height*factor
  canvas.getContext('2d').drawImage(img,(64-w)/2,(64-h)/2,w,h)
  img.close()
  const src=canvas.toDataURL('image/png')
  get('preview').src=src
  logo=src.split(',')[1]
 }catch{warning.textContent=tr('Выберите PNG, JPEG или WebP до 2 МБ.')}
 finally{button.disabled=false}
}

bind('activate',async()=>{
 const password=get('pass').value
 if(password!==get('repeat').value)throw Error(tr('Пароли не совпадают.'))
 if(password.trim()!==password||['$','{'].includes(password[0]))throw Error(tr('Пароль должен содержать 12–128 символов, без пробелов по краям и без $ или { в начале.'))
 await post('setup',{code:get('code').value.trim(),password,cloud:get('cloud').value.trim(),logo})
 get('code').value=get('pass').value=get('repeat').value=''
 try{
  await post('login',{username:setup.username,password})
 }catch{
  get('activate').hidden=true
  throw Error(tr('Пароль сохранён. Войдите в облако с новым паролем.'))
 }
 step(2)
})

bind('folder',async()=>{
 await post('shared-edit',{folderId:setup.folderId,expectedName:setup.name,expectedGiB:setup.gib,name:get('folder-name').value.trim(),gib:Number(get('gib').value)})
 step(3)
 fetch('/space/Space.exe',{method:'HEAD',redirect:'error'}).then(r=>{get('installer').hidden=!r.ok}).catch(()=>{})
})

bind('invite',async()=>{
 const data=await post('invite',{label:tr('Команда'),limit:Number(get('count').value),days:7,grants:{[setup.folderId]:get('role').value}})
 get('invite').hidden=true
 get('result').hidden=false
 get('link').value=location.origin+'/space/#join='+data.token
 exitLink.className='primary'
 exitLink.style.marginTop='16px'
})
get('copy').onclick=async()=>{
 get('link').select()
 try{await navigator.clipboard.writeText(get('link').value);get('copy').textContent=tr('Скопировано')}
 catch{warning.textContent=tr('Скопируйте выделенную ссылку вручную.')}
}
window.addEventListener('space-language-change',e=>{if(pending)e.preventDefault()})
