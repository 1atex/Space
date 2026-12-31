// TOTP setup is local to this dialog. Never put secrets in links, logs or storage.
window.SpaceMFA=(()=>{
 const enterCode='<label>Код из приложения или резервный код<input name="otp" required autocomplete="one-time-code" maxlength="24" autocapitalize="off" spellcheck="false" placeholder="Код подтверждения"></label>'
 const password='<label>Пароль от аккаунта<input name="password" type="password" autocomplete="current-password" maxlength="1024" required></label>'
 function prompt(form){
  if(!form)return
  if(!form.querySelector('[name=otp]'))form.querySelector('[role=alert],button:not([type=button])').insertAdjacentHTML('beforebegin',enterCode)
  form.querySelector('[name=otp]').focus()
 }
 function codes(list){
  modal('Сохраните резервные коды',
   notice('Если телефон потеряется, введите один из кодов после пароля. Каждый код работает один раз. После закрытия окна этот список больше не появится.')+
   '<div class="mfa-codes">'+list.map(c=>'<code>'+esc(c)+'</code>').join('')+'</div>'+
   '<button class="flat" type="button" id="mfa-save">'+icon('download')+'Скачать коды</button>'+
   '<button class="primary" type="button" data-do="close">Я сохранил коды</button>')
  $('#mfa-save').onclick=()=>{
   const a=document.createElement('a')
   a.href=URL.createObjectURL(new Blob(['Space · '+location.hostname+'\n\n'+list.join('\n')+'\n'],{type:'text/plain;charset=utf-8'}))
   a.download='Space-recovery.txt';a.click()
   setTimeout(()=>URL.revokeObjectURL(a.href),30000)
  }
 }
 function setup(){
  modal('Двухфакторная защита',
   notice('После пароля понадобится код из приложения-аутентификатора. Настройка займёт пару минут.')+
   notice('Перед включением завершите передачи. На ПК со входом по паролю и в сторонних WebDAV-клиентах пароль перестанет работать. В Space выберите вход через браузер. Уже подтверждённые в браузере ПК сохранят доступ.')+
   password,'Настроить',async d=>{
    const start=await api('mfa-start',d)
    if(!dlg.open)return
    modal('Добавьте аккаунт',
     notice('Откройте приложение-аутентификатор на телефоне. Добавьте аккаунт по QR-коду и введите шесть цифр. Настройка действует 10 минут.')+
     '<img class="mfa-qr" src="data:image/png;base64,'+esc(start.qr)+'" alt="QR-код для приложения-аутентификатора">'+
     '<details class="mfa-secret"><summary>Ввести ключ вручную</summary><code>'+esc(start.secret)+'</code>'+notice('Код по времени (TOTP), 6 цифр, 30 секунд. Храните ключ в секрете.')+'</details>'+
     '<label>Код из приложения<input name="otp" autocomplete="one-time-code" inputmode="numeric" pattern="[0-9]{6}" maxlength="6" placeholder="000000" required></label>',
     'Включить защиту',async data=>{
      const result=await api('mfa-confirm',data)
      if(dlg.open)codes(result.codes)
     })
    dlg.scrollTop=0
   })
 }
 function confirmChange(disable,recovered){
  modal(disable?'Отключить защиту?':'Выпустить новые коды?',
   notice(disable?'Войти в Space можно будет только с паролем. Резервные коды перестанут действовать.':'Новые коды заменят все предыдущие. Сохраните их перед закрытием окна.')+
   notice('На других браузерах сеанс завершится.')+
   password+(recovered?notice('Недавний вход подтверждён резервным кодом.'):enterCode),
   disable?'Отключить защиту':'Заменить коды',async d=>{
    const result=await api(disable?'mfa-disable':'mfa-recovery',d)
    if(!dlg.open)return
    if(disable){dlg.close();toast('Двухфакторная защита отключена')}
    else codes(result.codes)
   })
  if(disable)$('dialog button[type=submit]').classList.add('danger')
 }
 async function settings(){
  const state=await api('mfa-status')
  if(!dlg.open)return
  if(!state.enabled){
   if(state.available)setup()
   else modal('Двухфакторная защита',notice('Владелец сервера пока не включил настройку второго фактора.'))
   return
  }
  modal('Защита включена',
   notice('При входе потребуется пароль и код из приложения. Резервных кодов осталось — '+state.remaining+' из 8.')+
   '<button class="flat" type="button" id="mfa-rotate">Новые резервные коды</button>'+
   '<button class="flat red" type="button" id="mfa-disable">Отключить защиту</button>')
  $('#mfa-rotate').onclick=()=>confirmChange(false,state.recovered)
  $('#mfa-disable').onclick=()=>confirmChange(true,state.recovered)
 }
 return {prompt,settings}
})()
