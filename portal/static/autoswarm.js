'use strict'
async function AutoSwarmUI(selected){
 if(!me?.owner)return
 const owner=me.username
 const state=await api('autoswarm')
 if(!me?.owner||me.username!==owner)return
 function show(data){
  const actions=[]
  function row(symbol,title,caption,setting,on){
   const label=setting.folderId?(on?tr('Включено'):tr('Выключено')):(on?tr('Разрешено'):tr('Заблокировано'))
   const index=actions.push({...setting,enabled:!on})-1
   return '<div class="sh-line swarm-row">'+icon(symbol)+'<div><strong>'+esc(title)+'</strong><small>'+esc(caption)+'</small></div>'+
     '<button type="button" class="outline swarm-control" data-swarm="'+index+'" role="switch" aria-checked="'+on+'" aria-label="'+esc(title+' · AutoSwarm')+'">'+
     (on?icon('check'):'')+esc(label)+'</button></div>'
  }
  const roots=me.folders.filter(f=>!f.workspaceId&&!f.kind)
  const enabled=new Set(data.enabled||[])
  for(const id of enabled){
   if(!roots.some(f=>f.id===id))roots.push({id,name:tr('Скрытая или архивная папка')+' · '+id})
  }
  if(selected)roots.sort((a,b)=>Number(b.id===selected)-Number(a.id===selected))
  const folders=roots.map(f=>row('folder',f.name,enabled.has(f.id)?tr('Автоматический обмен включён'):tr('Автоматический обмен выключен'),{folderId:f.id},enabled.has(f.id)))
  const blocked=new Set(data.blocked||[])
  const users=new Set([...blocked,...Object.keys(data.devices)])
  const devices=Array.from(users,username=>{
   const codes=Object.hasOwn(data.devices,username)?data.devices[username]:[]
   const label=data.labels&&Object.hasOwn(data.labels,username)?data.labels[username]:username
   return row('monitor',label,codes.length?tr('ПК')+' · '+codes.join(', '):'',{username},!blocked.has(username))
  })
  modal('AutoSwarm',notice(tr('Разрешите передачу в локальной сети для отдельных общих папок. Участники сами выбирают, что раздавать на своём ПК.'))+
   '<h3>'+esc(tr('Включено папок'))+' · '+enabled.size+' / 32</h3>'+(folders.join('')||notice(tr('Нет общих папок')))+
   '<h3>'+esc(tr('Устройства'))+'</h3>'+notice(tr('Ограничение действует на все ПК участника. Доступ к облачному диску не изменится.'))+
   (devices.join('')||notice(tr('Подключённых ПК пока нет')))+act('sh-autoswarm','refresh-cw',tr('Обновить'),'flat'))
  const buttons=dlg.querySelectorAll('[data-swarm]')
  for(const button of buttons)button.onclick=async()=>{
   const change=actions[button.dataset.swarm]
   if(change.folderId&&change.enabled&&enabled.size>=32)return toast(tr('Сначала отключите одну из 32 папок.'))
   for(const b of buttons)b.disabled=true
   try{
    const reply=await api('autoswarm',change)
    if(!button.isConnected||!dlg.open||me?.username!==owner)return
    const top=dlg.scrollTop
    show(reply)
    dlg.scrollTop=top
    dlg.querySelector('[data-swarm="'+button.dataset.swarm+'"]')?.focus({preventScroll:true})
    toast(tr('Настройки AutoSwarm сохранены'))
   }catch(e){showError(e)}
   finally{for(const b of buttons)b.disabled=false}
  }
 }
 show(state)
}
