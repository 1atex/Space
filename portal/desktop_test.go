package main

import (
	"os/exec"
	"strings"
	"testing"
)

// Exercise the actual desktop bridge in a fresh JS context without requiring a browser.
func TestDesktopResume(t *testing.T) {
	node, err := exec.LookPath("node")
	if err != nil {
		t.Skip("Node.js is required for the desktop bridge test")
	}
	bridge, err := assets.ReadFile("static/desktop.js")
	if err != nil {
		t.Fatal(err)
	}
	const setup = `
const assert=require('node:assert/strict')
const crypto=require('node:crypto').webcrypto
const SpaceLang={desktop:true},window=globalThis,location=new URL('https://drive.example.org/space/?desktop=1#files/secret')
const history={replaceState(_,__,url){location.href=url}}
const storage=new Map(),localStorage={getItem:k=>storage.get(k),setItem:(k,v)=>storage.set(k,v),removeItem:k=>storage.delete(k)}
const dlg={open:false},BackupUI={busy:()=>false},Explorer={pending:()=>false,preferences:()=>({view:'grid'})},SpaceUI={currentTab:()=>'members'}
const openDevices=()=>new Set(),inLog=()=>false,updateFilter=()=>''
const $=s=>s==='.desk'?{}:s==='.rail'?{scrollTop:0}:null
const me={username:'reader',folders:[]},order='size',scrollY=320,mode='files',seq=7
let writes=0,dropping=0
window.veldiskBusy=()=>false
`
	const run = `
;(async()=>{
 const sleep=window.veldiskPrepareSleep
 assert.equal(sleep(),false)
 await DesktopSession.ready(seq)
 assert.equal(sleep(),true)
 assert(!JSON.stringify([...storage]).includes('secret'))
 assert(!JSON.stringify([...storage]).includes('reader'))
 location.searchParams.set('resume','1')
 const view=await DesktopSession.resume()
 assert.equal(view.scroll,320)
 assert.equal(view.files.view,'grid')
 assert.equal(location.hash,'#files/secret')
 assert(!location.searchParams.has('resume'))
 assert(!storage.size)
 await DesktopSession.ready(seq)
 dlg.open=true;assert.equal(sleep(),false);dlg.open=false
 writes++;assert.equal(sleep(),false);writes--
 dropping++;assert.equal(sleep(),false);dropping--
 window.veldiskBusy=()=>true;assert.equal(sleep(),false);window.veldiskBusy=()=>false
 assert.equal(sleep(),true)
 me.username='other'
 assert.equal(sleep(),false)
 location.searchParams.set('resume','1')
 assert(!await DesktopSession.resume())
 assert.equal(location.hash,'#files')
 await DesktopSession.ready(seq)
 localStorage.setItem=()=>{throw Error('Storage unavailable')}
 assert.equal(sleep(),false)
})().catch(err=>{console.error(err);process.exitCode=1})
`
	cmd := exec.Command(node, "-")
	cmd.Stdin = strings.NewReader(setup + "\n" + string(bridge) + "\n" + run)
	if out, err := cmd.CombinedOutput(); err != nil {
		t.Fatalf("desktop resume %v\n%s", err, out)
	}
}
