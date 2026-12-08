// UI regression checks with mocked HTTP responses; never connects to a database.
const { chromium } = require('playwright');
const fs = require('node:fs');
const assert = require('node:assert/strict');
const path = require('node:path');
(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || '/usr/bin/chromium', args: ['--no-sandbox'] });
  const page = await browser.newPage({viewport:{width:1280,height:900}});
  const errors = [], writes = [];
  page.on('pageerror', e => errors.push(e.message));
  const config = {database:{host:'localhost',port:5432,database:'test',user:'test',minPoolSize:1,maxPoolSize:10,commandTimeout:30},
    collections:{include:['public.*'],exclude:[]}, feature:{defaultLimit:100,maxLimit:1000},
    function:{include:[],exclude:[],volatileInclude:[],defaultTimeout:30,maxRows:100},
    auth:{enabled:true,defaultRole:'',adminRole:'admin',apiKey:{enabled:true,header:'X-API-Key'},jwt:{enabled:false,authority:'',audience:'',roleClaim:'roles'}}, tables:[]};
  const roles = [{name:'reader',description:'Read data',collectionsAllow:['public.orders'],collectionsDeny:[],
    functionsAllow:[],functionsDeny:[],columnRules:[],rowRules:[]}];
  await page.route('http://pgdh.test/**', async route => {
    const request=route.request(), url=new URL(request.url()), pathname=url.pathname;
    const files={'/admin/':'index.html','/admin/admin.js':'admin.js','/admin/i18n.js':'i18n.js'};
    if(files[pathname])return route.fulfill({contentType:pathname.endsWith('.js')?'text/javascript':'text/html',
      body:fs.readFileSync(path.join(__dirname,'../wwwroot/admin',files[pathname]),'utf8')});
    if(request.method()!=='GET'){
      const body=request.postDataJSON();writes.push({pathname,body,csrf:request.headers()['x-pgdatahub-csrf']});
      if(pathname==='/admin/config'){Object.assign(config,body);return route.fulfill({json:{message:'Configuration saved',restartRequired:false}})}
      if(pathname.startsWith('/auth/roles/')){
        const name=decodeURIComponent(pathname.split('/').pop()),i=roles.findIndex(r=>r.name===name),role={name,...body};
        if(i<0)roles.push(role);else roles[i]=role;
      }
      return route.fulfill({json:pathname==='/auth/apikeys'?{apiKey:'test-only-generated-key'}:{}});
    }
    const values={'/admin/session':{csrfToken:'test-csrf'},'/admin/config':config,'/auth/roles':roles,
      '/auth/apikeys':[], '/admin/config/lookup':{collections:[
        {id:'public.orders',type:'BASE TABLE',columns:['id','name']},
        {id:'public.customers',type:'BASE TABLE',columns:['id','name']},
        {id:'public.payments',type:'BASE TABLE',columns:['id','amount']}],functions:[]},
      '/admin/config/metadata-listener':{triggerInstalled:true,functionInstalled:true}};
    return route.fulfill({json:values[pathname]||{}});
  });
  await page.goto('http://pgdh.test/admin/');
  await page.waitForFunction(()=>document.querySelector('#connectionState')?.textContent.includes('Connected'));
  assert.equal(await page.locator('#loginWall').count(),0);
  await page.evaluate(()=>PgDataHubI18n.setLanguage('en'));
  await page.click('.nav[data-page=roles]');
  assert.equal(await page.locator('.nav').count(),3);
  assert.equal(await page.locator('#keys').isVisible(),true);
  await page.click('#newRole');
  await page.fill('#r_name','orders-client');
  await page.fill('#r_insert','public.orders');
  await page.click('#r_callow + button');
  await page.click('[data-li="1"]');
  assert.equal(await page.inputValue('#r_callow'),'');
  await page.click('#lookupDone');
  assert.equal(await page.inputValue('#r_callow'),'public.orders');
  await page.click('#saveRole');
  await page.waitForSelector('#keyDialog[open]');
  assert.equal(await page.inputValue('#k_role'),'orders-client');
  assert.equal(writes[0].csrf,'test-csrf');
  assert.deepEqual(writes[0].body.collectionsAllow,['public.orders']);
  assert.deepEqual(writes[0].body.insertAllow,['public.orders']);
  assert.deepEqual(writes[0].body.updateAllow,[]);
  assert.deepEqual(writes[0].body.deleteAllow,[]);
  await page.fill('#k_name','orders-service');
  await page.click('#createKey');
  await page.waitForSelector('#secretDialog[open]');
  assert.equal(await page.textContent('#rawKey'),'test-only-generated-key');
  assert.equal(writes.filter(w=>w.pathname==='/auth/apikeys').length,1);
  await page.click('[data-close=secretDialog]');
  await page.click('[data-edit="0"]');
  assert.equal(await page.isChecked('#r_createKey'),false);
  await page.click('#roleAdvanced summary');
  await page.fill('#r_cdeny','public.private');
  await page.evaluate(()=>PgDataHubI18n.setLanguage('tr'));
  assert.equal(await page.inputValue('#r_cdeny'),'public.private');
  await page.click('#saveRole');
  await page.waitForSelector('#roleDialog:not([open])', {state:'attached'});
  assert.deepEqual(writes.filter(w=>w.pathname==='/auth/roles/reader').at(-1).body.collectionsDeny,['public.private']);
  assert.equal(await page.locator('#keyDialog').isVisible(),false);
  await page.click('#newRole');
  await page.fill('#r_callow','public.legacy');
  await page.click('#r_callow + button');
  await page.click('[data-li="0"]');
  await page.click('[data-close=lookupDialog]');
  assert.equal(await page.inputValue('#r_callow'),'public.legacy');
  await page.click('[data-close=roleDialog]');
  await page.click('.nav[data-page=config]');
  // An old wildcard must not survive an explicit two-item selection.
  await page.fill('#collections_include','*');
  await page.click('#collections_include + button');
  await page.click('[data-li="1"]');
  await page.click('[data-li="2"]');
  await page.click('#lookupDone');
  assert.equal(await page.inputValue('#collections_include'),'public.orders, public.customers');
  await page.fill('#collections_exclude','public.orders');
  assert.equal(await page.locator('#collections_excludeConflict').isVisible(),true);
  const before=writes.length;
  await page.click('#saveConfig');
  assert.equal(writes.length,before);
  await page.fill('#collections_exclude','');
  await page.click('#saveConfig');
  await page.waitForFunction(()=>document.querySelector('#notice').textContent.includes('Configuration')||document.querySelector('#notice').textContent.includes('kayded'));
  const configWrite=writes.findLast(w=>w.pathname==='/admin/config');
  assert.deepEqual(configWrite.body.collections.include,['public.orders','public.customers']);
  assert.deepEqual(configWrite.body.collections.exclude,[]);
  await page.waitForFunction(()=>document.querySelector('#collectionCount').textContent==='2');
  await page.click('.nav[data-page=roles]');
  await page.setViewportSize({width:390,height:844});
  await page.screenshot({path:path.resolve(__dirname,'../../admin-mobile.png'),fullPage:true});
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
  assert.deepEqual(errors,[]);
  console.log('PASS: combined access page, staged picker, role-to-key flow, CSRF, editing, Turkish, mobile layout');
  await browser.close();
})().catch(e=>{console.error(e);process.exit(1)});
