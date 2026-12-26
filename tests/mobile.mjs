import fs from 'node:fs'
import vm from 'node:vm'
import assert from 'node:assert/strict'
import {setTimeout as sleep} from 'node:timers/promises'
const url=new URL(process.argv[2])
assert.equal(url.hostname,'127.0.0.1')
const html=await (await fetch(url)).text()
const elements=new Map()
function element(tag){
 return {tag,children:[],append(item){this.children.push(item)},replaceChildren(){this.children=[]},remove(){},click(){this.onclick?.()}}
}
for(const [,id] of html.matchAll(/id="([^"]+)"/g))elements.set(id,element(id))
const get=id=>elements.get(id)
const storage=new Map()
const store={getItem:k=>storage.get(k),setItem:(k,v)=>storage.set(k,v)}
let update,download
const document={
 getElementById:get,addEventListener(){},body:element('body'),
 createElement(tag){
 const e=element(tag)
 if(tag==='a')e.onclick=()=>{download=fetch(new URL(e.href,url)).then(r=>r.text())}
 return e
 }
}
const offsets=[]
class Xhr{
 upload={}
 headers={}
 open(method,path){this.path=path;this.method=method}
 setRequestHeader(k,v){this.headers[k]=v}
 async send(data){
 if(this.path.startsWith('/part?')){
 offsets.push(Number(new URL(this.path,url).searchParams.get('offset')))
 if(offsets.length===2){this.onerror();return}
 }
 const r=await fetch(new URL(this.path,url),{method:this.method,headers:this.headers,body:data})
 this.status=r.status;this.onload()
 }
}
const context={document,location:url,navigator:{userAgent:process.argv[3]?'Windows':'Android'},history:{replaceState(){}},window:{localStorage:store,sessionStorage:store},crypto,XMLHttpRequest:Xhr,
 setInterval:f=>{update=f},setTimeout,confirm:()=>true,AbortSignal,fetch:(path,options)=>fetch(new URL(path,url),options)}
vm.runInNewContext(html.split('<script>')[1].split('</script>')[0],context)
const log=get('log')
if(process.argv[3]){
 assert.equal(url.hash,'')
 assert.equal(get('pin').hidden,false)
 get('pin').value='123'
 await get('confirm').onclick()
 assert.match(get('tip').textContent,/六位数字/)
 get('pin').value=process.argv[3]
 get('name').value='电脑浏览器'
 await get('confirm').onclick()
 for(let n=0;n<30&&!log.children.length;n++){await sleep(100);await update()}
 assert.ok(log.children.length)
 const sample=new File(['web data'],'网页样例.txt')
 Object.defineProperty(sample,'webkitRelativePath',{value:'网页目录/子目录/网页样例.txt'})
 await get('directory').onchange({target:{files:[sample]}})
 assert.match(get('notice').textContent,/已发送 网页目录/)
 const list=await (await context.fetch('/messages',{headers:{'X-Huchuan':'1','X-Session':storage.get('session')}})).json()
 const folder=list.messages.find(m=>m.folder===1&&!m.mine)
 assert.ok(folder)
 const action=async path=>await (await context.fetch('/'+path,{method:'POST',headers:{'X-Huchuan':'1','X-Session':storage.get('session')}})).json()
 const {nodes}=await action('tree?id='+folder.id)
 const find=nodes.findIndex(x=>x.name==='目录/清单.txt')
 assert.ok(find>=0)
 const file=await action('ticket?id='+folder.id+'&index='+find)
 assert.equal(await (await context.fetch('/file/'+file.ticket)).text(),'逐项下载')
 const archive=await action('ticket?id='+folder.id)
 const zip=await context.fetch('/file/'+archive.ticket)
 assert.equal(zip.headers.get('content-type'),'application/zip')
 assert.equal(Buffer.from(await zip.arrayBuffer()).subarray(0,2).toString(),'PK')
 get('text').value='来自电脑浏览器'
 await get('compose').onsubmit({preventDefault(){}})
 await get('leave').onclick()
 process.exit(0)
}
get('name').value='网页验证手机'
await get('confirm').onclick()
for(let n=0;n<50&&log.children.length<2;n++){await sleep(100);await update()}
assert.ok(log.children.length,'手机收到电脑发送的文件')
const button=log.children[0].children[1].children[0].children.at(-1)
await button.onclick()
assert.equal(await download,'电脑发送内容')
get('text').value='来自安卓网页的文字'
await get('compose').onsubmit({preventDefault(){}})
const input=get('select')
input.files=[new File(['从手机上传'],'手机上传.txt')]
await input.onchange({target:input})
assert.equal(get('basket').children.length,1)
assert.equal(log.children.length,3)
get('basket').children[0].children.at(-1).click()
assert.equal(get('basket').children.length,0)
await input.onchange({target:input})
await get('compose').onsubmit({preventDefault(){}})
assert.equal(log.children.length,4)
input.files=[new File([new Uint8Array(4*1024*1024+57).fill(119)],'中断续传.bin')]
await input.onchange({target:input})
assert.equal(offsets.length,0)
await get('compose').onsubmit({preventDefault(){}})
assert.deepEqual(offsets,[0,4194304,4194304])
assert.equal(log.children.length,5)
const picture=log.children[1].children[1].children[0].children.at(-1).children[0]
assert.equal(picture.textContent,'预览')
await picture.onclick()
const img=get('screen').children[0]
assert.equal(img.tag,'img')
assert.equal((await fetch(new URL(img.src,url))).headers.get('content-type'),'image/png')
get('closeViewer').click()
assert.equal(get('viewer').hidden,true)
await get('leave').onclick()
assert.equal(get('state').textContent,'未连接')
assert.equal(get('pin').hidden,false)
get('pin').value='123 456'
context.fetch=(path,options)=>fetch(new URL(path,url),{...options,headers:{...options.headers,'X-Forwarded-For':'test'}})
await get('confirm').onclick()
assert.match(get('tip').textContent,/电脑已收到请求/)
console.log('PASS embedded mobile JS with simulated DOM over HTTP')
