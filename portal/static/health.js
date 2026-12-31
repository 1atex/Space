const HealthUI=(()=>{
 const button=()=>act('health','hard-drive','Сервер','flat')
 const line=(label,value,danger=false)=>'<div class="health-line'+(danger?' alert':'')+'"><span>'+esc(label)+'</span><strong>'+esc(value)+'</strong></div>'
 const metric=(label,used,total)=>'<section>'+line(label,size(used)+' из '+size(total),used>=total*.9)+'<progress max="'+total+'" value="'+Math.min(used,total)+'"></progress></section>'
 async function open(){
  modal('Состояние сервера','<div class="server-health"><p class="muted">Получаем данные…</p></div>')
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
    const time=new Date().toLocaleTimeString('ru-RU')
    const disk=s.total?metric('Диск временных файлов',s.total-s.free,s.total)+line('Доступно на диске',size(s.free),s.free<4294967296):''
    host.innerHTML='<header><strong>Space '+esc(s.version)+'</strong><small>Обновлено в '+time+'</small></header>'+
     disk+(s.quota?metric('Квоты папок',s.used,s.quota):'')+
     '<h3>Сейчас</h3>'+line('Пользователи в сети',s.online)+line('Загрузки на диск',s.uploads)+(s.planned?metric('Передано',s.done,s.planned):'')+line('Потоки Space Drop',s.drops)+line('Активные запросы',s.active)+
     '<h3>Портал</h3>'+line('Работает',Math.floor(s.uptime/3600)+' ч '+Math.floor(s.uptime/60)%60+' мин')+
     (s.rss?line('Память процесса',size(s.rss))+line('CPU · 100% на ядро',cpu):'')+
     line('Запросы за 5 минут',s.requests)+line('Ошибки 5xx за 5 минут',s.errors,s.errors>0)
   }catch(e){if(host.isConnected)host.innerHTML=notice(e.message+' Повторяем через 5 секунд.')}
   if(host.isConnected&&dlg.open)setTimeout(poll,5000)
  }
  await poll()
 }
 return {open,button}
})()
