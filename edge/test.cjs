const {chromium}=require('playwright'), assert=require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({channel:'msedge',headless:true});
 try{
 const page=await browser.newPage();
 page.on('pageerror',console.error); page.setDefaultTimeout(2000); await page.setContent('<main></main>');
 await page.evaluate(()=>{
 window.sent=[]; const attach=Element.prototype.attachShadow; Element.prototype.attachShadow=function(){ return attach.call(this,{mode:"open"}) };
 window.chrome=window.chrome||{}; window.chrome.runtime={sendMessage:async m=>{sent.push(m);return {}}};
 window.chrome.storage={local:{get:async()=>({enabled:true}),set:()=>{}}};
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
 console.log('Edge fixture passed');
 } finally {await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
