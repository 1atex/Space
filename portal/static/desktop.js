'use strict'
// A renderer can go away while its native window stays minimized. Persist only
// view preferences. The host retains the URL and sends it back on resume.
const DesktopSession=(()=>{
 if(!SpaceLang.desktop)return null
 const key='space.desktop.position.v1'
 let active=null
 const route=()=>location.hash||'#files'
 async function identity(user,hash){
  const bytes=new TextEncoder().encode(JSON.stringify([user,hash]))
  const digest=await crypto.subtle.digest('SHA-256',bytes)
  return btoa(String.fromCharCode(...new Uint8Array(digest)))
 }
 function clear(){
  active=null
  try{localStorage.removeItem(key)}catch{}
 }
 function blankLogin(){
  const form=$('.auth form')
  if(route()!=='#files'||!form||form.querySelectorAll('input:not([name=remember])').length!==2||form.elements.remember?.checked===false)return false
  return form.querySelector('input[name=username]')?.value===''&&
   form.querySelector('input[name=password][type=password]')?.value===''&&
   form.querySelector('[role=alert]')?.textContent===''&&form.querySelector('[type=submit]')?.disabled===false
 }
 function prepare(){
  if(dlg.open||window.veldiskBusy()||writes||dropping||BackupUI.busy())return false
  if(!me)return blankLogin()
  if(!active||active.seq!==seq||active.user!==me?.username||active.hash!==route())return false
  if(!$('.desk'))return false
  if($('.find input')?.value||$('form,[contenteditable=true],.drop.over,#view .loading,#working:not([hidden])'))return false
  if(Explorer.pending()||openDevices().size||inLog()&&(logbook.loading||logbook.expanded))return false
  if(mode==='backups'&&!BackupUI.canSleep())return false
  const snapshot={identity:active.identity,at:Date.now(),files:Explorer.preferences(),order,
   focus:me.folders.findIndex(f=>f.id===focusFolder),workspace:SpaceUI.currentTab(),
   filter:updateFilter(),versions:$('[data-do=versions]')?.getAttribute('aria-pressed')==='true',
   scroll:scrollY,rail:$('.rail').scrollTop}
  try{
   const data=JSON.stringify(snapshot)
   localStorage.setItem(key,data)
   return localStorage.getItem(key)===data
  }catch{return false}
 }
 async function ready(id,snapshot){
  const user=me?.username,hash=route()
  if(!user||seq!==id||!/^#(?:files(?:\/.*)?|spaces(?:\/[0-9a-f]{24})?|history|trash|people|links|backups|delivery(?:\/sent)?)$/.test(hash))return
  if(snapshot){
   if(Number.isFinite(snapshot.scroll))window.scrollTo(0,snapshot.scroll)
   if(Number.isFinite(snapshot.rail))$('.rail').scrollTop=snapshot.rail
  }
  try{
   const token=await identity(user,hash)
   if(seq===id&&me?.username===user&&route()===hash)active={seq:id,user,hash,identity:token}
  }catch{} // No secure context or storage means the window must stay live.
 }
 async function resume(){
  const url=new URL(location.href)
  if(url.searchParams.get('resume')!=='1')return null
  url.searchParams.delete('resume')
  const hash=route(),user=me?.username
  let snapshot
  try{
   const data=JSON.parse(localStorage.getItem(key))
   clear()
   if(user&&data&&Date.now()-data.at>=0&&Date.now()-data.at<43200000&&
      data.identity===await identity(user,hash))snapshot=data
  }catch{}
  if(hash!==route()||me?.username!==user)return null
  if(!snapshot)url.hash='files'
  history.replaceState(null,'',url)
  return snapshot
 }
 window.veldiskPrepareSleep=prepare
 return {ready,resume,clear}
})()
