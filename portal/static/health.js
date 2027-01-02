const HealthUI=(()=>{
 const button=()=>act('health','hard-drive',tr('Сервер'),'flat')
 const line=(label,value,danger=false)=>'<div class="health-line'+(danger?' alert':'')+'"><span>'+esc(label)+'</span><strong>'+esc(value)+'</strong></div>'
 const metric=(label,used,total)=>'<section>'+line(label,size(used)+' '+tr('из')+' '+size(total),used>=total*.9)+'<progress max="'+total+'" value="'+Math.min(used,total)+'"></progress></section>'
 async function open(){
  modal(tr('Состояние сервера'),'<div class="server-health"><p class="muted">'+tr('Получаем данные…')+'</p></div>')
  const host=dlg.querySelector('.server-health')
  let last,stamp
  async function poll(){
   if(!host.isConnected||!dlg.open)return
   if(!document.hidden)try{
    const s=await api('server-health')
    if(!host.isConnected||!dlg.open)return
    const now=performance.now(),seconds=(now-stamp)/1000
    const cpu=last&&s.cpuMicros>=last.cpuMicros&&s.uptime>=last.uptime&&seconds>0?((s.cpuMicros-last.cpuMicros)/seconds/10000).toFixed(1)+'%':'…'
    last=s;stamp=now
    const time=new Date().toLocaleTimeString(SpaceLang.locale)
    const disk=s.total?metric(tr('Диск временных файлов'),s.total-s.free,s.total)+line(tr('Доступно на диске'),size(s.free),s.free<4294967296):''
    host.innerHTML='<header><strong>Veldisk '+esc(s.version)+'</strong><small>'+tr('Обновлено в')+' '+time+'</small></header>'+
     line(tr('Адрес сервера'),location.host)+
     line(tr('Двухфакторная защита'),s.mfaAvailable?tr('Доступна'):tr('Отключена'))+
     line(tr('История файлов'),s.historyAvailable?tr('Доступна'):tr('Отключена'))+
     disk+(s.quota?metric(tr('Квоты папок'),s.used,s.quota):'')+
     '<h3>'+tr('Локальный архив сервера')+'</h3>'+
     (s.localBackup?line(tr('Проверен'),new Date(s.localBackup.verified*1000).toLocaleString(SpaceLang.locale))+
       line(tr('Размер архива'),size(s.localBackup.bytes)):notice(tr('Нет сведений о проверке локального архива.')))+
     '<a class="flat" href="#backups">'+icon('shield-check')+tr('Резервные копии')+'</a>'+
     '<h3>'+tr('Сейчас')+'</h3>'+line(tr('Пользователи в сети'),s.online)+line(tr('Загрузки на диск'),s.uploads)+(s.planned?metric(tr('Передано'),s.done,s.planned):'')+line(tr('Потоки Veldisk Drop'),s.drops)+line(tr('Активные запросы'),s.active)+
     '<h3>'+tr('Портал')+'</h3>'+line(tr('Работает'),Math.floor(s.uptime/3600)+' '+tr('ч')+' '+Math.floor(s.uptime/60)%60+' '+tr('мин'))+
     (s.rss?line(tr('Память процесса'),size(s.rss))+line(tr('CPU · 100% на ядро'),cpu):'')+
     line(tr('Запросы за 5 минут'),s.requests)+line(tr('Ошибки 5xx за 5 минут'),s.errors,s.errors>0)
   }catch(e){if(host.isConnected)host.innerHTML=notice(e.message+' '+tr('Повторяем через 5 секунд.'))}
   if(host.isConnected&&dlg.open)setTimeout(poll,5000)
  }
  await poll()
 }
 return {open,button}
})()
