const {chromium}=require('playwright'), assert=require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({channel:'msedge',headless:true});
 try{
 const page=await browser.newPage();
 page.on('pageerror',console.error); page.setDefaultTimeout(2000); await page.setContent('<main></main>');
 await page.evaluate(()=>{
 window.sent=[]; const attach=Element.prototype.attachShadow; Element.prototype.attachShadow=function(){ return attach.call(this,{mode:"open"}) };
 window.chrome=window.chrome||{}; window.chrome.runtime={sendMessage:async m=>{sent.push(m);return {}}};
 window.saved={enabled:true};
 window.chrome.storage={local:{get:async()=>saved,set:x=>Object.assign(saved,x)}};
 window.add=(msg,width='86%')=>{
 const d=document.createElement('div'); d.style.maxWidth=width;
 d.innerHTML='<div style="max-width:100%"><div style="border-radius:20px;padding:7px 14px"></div></div><span>timestamp</span>';
 d.firstChild.firstChild.textContent=msg; document.querySelector('main').append(d);
 };
 add('old');
 });
 await page.addScriptTag({path:__dirname+'/extension/happy.js'});
 await page.waitForTimeout(3000);
 await page.evaluate(()=>{add('my question','84%');add('partial')});
 await page.waitForTimeout(600);
 await page.evaluate(()=>document.querySelector('main').lastChild.firstChild.firstChild.textContent='finished');
 await page.waitForTimeout(2200);
 assert.deepEqual(await page.evaluate(()=>sent),[{action:'read',text:'finished'}]);
 await page.evaluate(()=>document.querySelector('body > div').shadowRoot.querySelector('#stop').click());
 await page.evaluate(()=>document.querySelector('body > div').shadowRoot.querySelector('#read').click());
 assert.deepEqual(await page.evaluate(()=>sent.map(x=>x.action)),['read','stop','read']);
 const grip=page.locator('#move');
 const start=await grip.boundingBox();
 await page.mouse.move(start.x+10,start.y+10);
 await page.mouse.down();
 await page.mouse.move(610,410,{steps:6});
 await page.mouse.up();
 await page.waitForFunction(()=>window.saved.toolbarPosition);
 const saved=await page.evaluate(()=>window.saved.toolbarPosition);
 assert(Math.abs(saved.x-595)<2 && Math.abs(saved.y-395)<2);
 await page.setViewportSize({width:420,height:300});
 await page.waitForTimeout(100);
 const box=await page.locator('body > div').boundingBox();
 assert(box.x>=0 && box.y>=0 && box.x+box.width<=420 && box.y+box.height<=300);
 await grip.dblclick();
 assert.equal(await page.evaluate(()=>window.saved.toolbarPosition),null);
 console.log('Edge fixture passed');
 } finally {await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
