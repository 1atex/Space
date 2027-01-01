'use strict'
const TeamUI=(()=>{
 const button=()=>act('team-open','users-round',tr('Перенос команды'),'outline')
 const cmd=(name,i,label,style='flat')=>act('team-'+name,i,label,style)
 const title=()=>tr('Перенос команды')
 function download(format,text,name='Space-team'){
  const blob=new Blob([text],{type:format==='csv'?'text/csv;charset=utf-8':'application/json;charset=utf-8'})
  const a=document.createElement('a')
  a.href=URL.createObjectURL(blob)
  a.download=name+'.'+format
  a.click()
  setTimeout(()=>URL.revokeObjectURL(a.href),30000)
 }
 function open(){
  if(!me?.owner)return
  modal(title(),'<div class="team">'+notice(tr('Общие папки, квоты, участники, личные права и группы. Файлы, пространства, пароли и ссылки остаются на сервере.'))+
   '<h3>'+tr('Сохранить на компьютер')+'</h3><div class="team-buttons">'+
   cmd('csv','download',tr('Таблица CSV'))+cmd('json','download',tr('Настройки JSON'))+'</div>'+
   notice(tr('В файле есть логины и названия папок. Храните его в безопасном месте.'))+
   '<h3>'+tr('Импорт на этот сервер')+'</h3>'+
   notice(tr('Выберите CSV в UTF-8 или JSON версии 1 до 1 МиБ. Вы сможете проверить изменения до сохранения.'))+
   '<input id="team-file" hidden type="file" accept=".csv,.json"><div class="team-buttons">'+
   cmd('file','upload',tr('Выбрать файл'),'primary')+cmd('sample','file-text',tr('Пример CSV'),'outline')+'</div>'+
   '<p role="alert"></p></div>')
  const picker=$('#team-file')
  picker.onchange=async()=>{
   const f=picker.files[0]
   if(!f)return
   picker.value=''
   try{
    if(!/\.(csv|json)$/i.test(f.name)||f.size>1048576||!f.size)throw Error(tr('Выберите непустой CSV или JSON до 1 МиБ.'))
    const text=new TextDecoder('utf-8',{fatal:true}).decode(await f.arrayBuffer())
    if(picker.isConnected)await inspect({format:f.name.toLowerCase().endsWith('.csv')?'csv':'json',text},f.name,picker)
   }catch(e){if(picker.isConnected)showError(e instanceof TypeError?Error(tr('Проверьте кодировку файла. Нужен UTF-8.')):e)}
  }
 }
 async function inspect(input,name,picker){
  const {source,target}=await api('team-inspect',input)
  if(!picker.isConnected||!dlg.open)return
  const accounts=new Set(target)
  const mapping=Object.fromEntries(source.map(s=>[s,accounts.has(s)?s:'']))
  function match(){
   const list=source.map((s,i)=>'<label><span>'+esc(s)+'</span><input autocomplete="off" list="team-logins" name="user'+i+'" value="'+esc(mapping[s])+'" placeholder="'+tr('Пропустить')+'"></label>').join('')
   modal(tr('Сопоставить участников'),'<div class="team"><strong>'+esc(name)+'</strong>'+
    (list?notice(tr('Проверьте совпадения. Введите логин на этом сервере или оставьте поле пустым. Новые аккаунты не создаются.'))+
    '<datalist id="team-logins">'+target.map(n=>'<option value="'+esc(n)+'"></option>').join('')+'</datalist>'+
    '<div class="team-match"><div><span>'+tr('В файле')+'</span><span>'+tr('На сервере')+'</span></div>'+list+'</div>':
    notice(tr('В файле нет участников. Проверьте папки и группы.')))+
    '</div>',tr('Проверить изменения'),async values=>{
     const current=$('dialog .team'),used=new Set()
     for(const [i,s] of source.entries()){
      const user=values['user'+i].trim()
      if(user&&(!accounts.has(user)||used.has(user)))throw Error(tr('Выберите разные логины из списка или оставьте поля пустыми.'))
      mapping[s]=user
      used.add(user)
     }
     const payload={...input,mapping}
     const {plan}=await api('team-preview',payload)
     if(current.isConnected&&dlg.open)preview(plan,payload,match)
    })
  }
  match()
 }
 const grants=g=>Object.entries(g).map(([name,value])=>name+' · '+role(value)).join(', ')
 function preview(plan,payload,back){
  const block=(label,items,describe)=>items?.length?'<section><h3>'+label+' · '+items.length+'</h3>'+items.map(x=>'<div class="team-line">'+esc(describe(x))+'</div>').join('')+'</section>':''
  const quota=f=>f.name+' · '+f.quotaGiB+' '+tr('ГиБ')
  const user=m=>m.username+' → '+grants(m.grants)
  const group=g=>g.name+' → '+grants(g.grants)+' · '+(g.members.join(', ')||tr('Без участников'))
  const changes=[plan.folders,plan.members,plan.groups].some(x=>x?.length)
  const body='<div class="team">'+
   (changes?notice(tr('Проверьте, кому откроется доступ. Новая группа может расширить права участника.')):notice(tr('Нет новых папок, групп или прав для добавления.')))+
   '<div class="team-review">'+
   block(tr('Создать папки'),plan.folders,quota)+block(tr('Добавить личные права'),plan.members,user)+block(tr('Создать группы'),plan.groups,group)+
   block(tr('Без доступа по импорту'),plan.skipped,n=>n)+
   block(tr('Сохранить текущие лимиты'),plan.existing,quota)+block(tr('Сохранить текущие личные права'),plan.keptRoles,user)+
   block(tr('Оставить группы без изменений'),plan.keptGroups,n=>n)+'</div>'+
   '<button type="button" class="flat team-back">'+icon('arrow-left')+tr('К сопоставлению')+'</button>'+
   (changes?'':cmd('invite','user-plus',tr('Пригласить людей')))+'</div>'
  modal(tr('Проверка переноса'),body,changes?tr('Применить изменения'):'',async()=>{
   const current=$('dialog .team')
   current.querySelector('.team-back').disabled=true
   try{
    await api('team-apply',{...payload,revision:plan.revision})
    if(!current.isConnected||!dlg.open)return
    modal(tr('Перенос завершён'),'<div class="team">'+notice(tr('Изменения сохранены. Для новых участников можно создать отдельную ссылку с числом мест.'))+
     cmd('invite','user-plus',tr('Пригласить людей'))+act('close','check',tr('Готово'),'primary')+'</div>')
    me=await api('profile')
    await render()
   }finally{if(current.isConnected)current.querySelector('.team-back').disabled=false}
  })
  $('dialog .team-back').onclick=back
 }
 async function action(op){
  if(!me?.owner)return
  if(op==='team-open')return open()
  if(op==='team-invite')return invite()
  if(op==='team-file')return $('#team-file').click()
  if(op==='team-sample')return download('csv','\uFEFFusername,group,folder,role,quotaGiB\r\nalex,Editors,Projects,write,10\r\nsam,Editors,Projects,write,10\r\nlee,,Projects,read,10\r\n','Space-example')
  if(op==='team-csv'||op==='team-json'){
   const format=op.slice(5),current=$('dialog .team')
   const result=await api('team-export',{format})
   if(current?.isConnected&&dlg.open)download(format,result.text)
  }
 }
 return {button,action,open}
})()
