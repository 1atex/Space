// TOTP setup is local to this dialog. Never put secrets in links, logs or storage.
window.SpaceMFA=(()=>{
 const enterCode='<label>'+tr('Код из приложения или резервный код')+'<input name="otp" required autocomplete="one-time-code" maxlength="24" autocapitalize="off" spellcheck="false" placeholder="'+tr('Код подтверждения')+'"></label>'
 const password='<label>'+tr('Пароль от аккаунта')+'<input name="password" type="password" autocomplete="current-password" maxlength="1024" required></label>'
 function prompt(form){
  if(!form)return
  if(!form.querySelector('[name=otp]'))form.querySelector('[role=alert],button:not([type=button])').insertAdjacentHTML('beforebegin',enterCode)
  form.querySelector('[name=otp]').focus()
 }
 function codes(list){
  modal(tr('Сохраните резервные коды'),
   notice(tr('Если телефон потеряется, введите один из кодов после пароля. Каждый код работает один раз. После закрытия окна этот список больше не появится.'))+
   '<div class="mfa-codes">'+list.map(c=>'<code>'+esc(c)+'</code>').join('')+'</div>'+
   '<button class="flat" type="button" id="mfa-save">'+icon('download')+tr('Скачать коды')+'</button>'+
   '<button class="primary" type="button" data-do="close">'+tr('Я сохранил коды')+'</button>')
  $('#mfa-save').onclick=()=>{
   const a=document.createElement('a')
   a.href=URL.createObjectURL(new Blob(['Veldisk · '+location.hostname+'\n\n'+list.join('\n')+'\n'],{type:'text/plain;charset=utf-8'}))
   a.download='Space-recovery.txt';a.click()
   setTimeout(()=>URL.revokeObjectURL(a.href),30000)
  }
 }
 function setup(){
  modal(tr('Двухфакторная защита'),
   notice(tr('После пароля понадобится код из приложения-аутентификатора. Настройка займёт пару минут.'))+
   notice(tr('Перед включением завершите передачи. На ПК со входом по паролю и в сторонних WebDAV-клиентах пароль перестанет работать. В Veldisk выберите вход через браузер. Уже подтверждённые в браузере ПК сохранят доступ.'))+
   password,tr('Настроить'),async d=>{
    const start=await api('mfa-start',d)
    if(!dlg.open)return
    modal(tr('Добавьте аккаунт'),
     notice(tr('Откройте приложение-аутентификатор на телефоне. Добавьте аккаунт по QR-коду и введите шесть цифр. Настройка действует 10 минут.'))+
     '<img class="mfa-qr" src="data:image/png;base64,'+esc(start.qr)+'" alt="'+tr('QR-код для приложения-аутентификатора')+'">'+
     '<details class="mfa-secret"><summary>'+tr('Ввести ключ вручную')+'</summary><code>'+esc(start.secret)+'</code>'+notice(tr('Код по времени (TOTP), 6 цифр, 30 секунд. Храните ключ в секрете.'))+'</details>'+
     '<label>'+tr('Код из приложения')+'<input name="otp" autocomplete="one-time-code" inputmode="numeric" pattern="[0-9]{6}" maxlength="6" placeholder="000000" required></label>',
     tr('Включить защиту'),async data=>{
      const result=await api('mfa-confirm',data)
      if(dlg.open)codes(result.codes)
     })
    dlg.scrollTop=0
   })
 }
 function confirmChange(disable,recovered){
  modal(disable?tr('Отключить защиту?'):tr('Выпустить новые коды?'),
   notice(disable?tr('Войти в Veldisk можно будет только с паролем. Резервные коды перестанут действовать.'):tr('Новые коды заменят все предыдущие. Сохраните их перед закрытием окна.'))+
   notice(tr('На других браузерах сеанс завершится.'))+
   password+(recovered?notice(tr('Недавний вход подтверждён резервным кодом.')):enterCode),
   disable?tr('Отключить защиту'):tr('Заменить коды'),async d=>{
    const result=await api(disable?'mfa-disable':'mfa-recovery',d)
    if(!dlg.open)return
    if(disable){dlg.close();toast(tr('Двухфакторная защита отключена'))}
    else codes(result.codes)
   })
  if(disable)$('dialog button[type=submit]').classList.add('danger')
 }
 async function settings(){
  const state=await api('mfa-status')
  if(!dlg.open)return
  if(!state.enabled){
   if(state.available)setup()
   else modal(tr('Двухфакторная защита'),notice(tr('Владелец сервера пока не включил настройку второго фактора.')))
   return
  }
  modal(tr('Защита включена'),
   notice(tr('При входе потребуется пароль и код из приложения. Резервных кодов осталось —')+' '+state.remaining+' '+tr('из 8.'))+
   '<button class="flat" type="button" id="mfa-rotate">'+tr('Новые резервные коды')+'</button>'+
   '<button class="flat red" type="button" id="mfa-disable">'+tr('Отключить защиту')+'</button>')
  $('#mfa-rotate').onclick=()=>confirmChange(false,state.recovered)
  $('#mfa-disable').onclick=()=>confirmChange(true,state.recovered)
 }
 return {prompt,settings}
})()
