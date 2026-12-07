'use strict';
const base=location.pathname.replace(/\/$/,''),$=id=>document.getElementById(id);let csrf='';
function status(text,error=false){$('status').textContent=text;$('status').classList.toggle('error',error);}
async function api(route,body,absolute=false){const response=await fetch(absolute?route:base+route,{method:body===undefined?'GET':'POST',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF':csrf,'X-Portal':'1'},body:body===undefined?undefined:JSON.stringify(body)});if(response.headers.has('X-CSRF'))csrf=response.headers.get('X-CSRF');let result=null;if(response.status!==204)result=await response.json();if(!response.ok)throw Error((result?.error||'تعذر إتمام الطلب')+(/^[0-9a-f]{32}$/i.test(result?.trace??'')?' • معرّف التتبع: '+result.trace:''));return result;}
async function run(work){try{await work();}catch(e){status(e.message,true);}}
function element(tag,text){const e=document.createElement(tag);if(text!==undefined)e.textContent=text;return e;}
function table(rows,columns,actions){const t=element('table'),head=element('tr');for(const [,label]of columns)head.append(element('th',label));if(actions)head.append(element('th','إجراءات'));t.append(head);for(const row of rows){const tr=element('tr');for(const[key]of columns)tr.append(element('td',row[key]??'—'));if(actions){const td=element('td');actions(row,td);tr.append(td);}t.append(tr);}$('result').replaceChildren(t);if(!rows.length)$('result').append(element('p','لا توجد سجلات.'));}
function button(parent,title,action){const b=element('button',title);b.addEventListener('click',()=>run(async()=>{b.disabled=true;try{await action();}finally{b.disabled=false;}}));parent.append(b);}
async function users(){const rows=await api('/users');table(rows,[['name','الاسم'],['phone','الهاتف'],['email','البريد'],['job','الوظيفة'],['department','الإدارة'],['role','الدور: 0 موظف / 1 أدمن'],['approval','القبول: 0 انتظار / 1 مقبول / 2 مرفوض']],(u,td)=>{button(td,'فحص الحساب',()=>accountSupport(u));button(td,'تصحيح الاسم',async()=>{const name=prompt('الاسم الصحيح للحساب — يسجل هذا التغيير باسم المالك:',u.name);if(name===null||name.trim()===u.name)return;if(!name.trim())throw Error('أدخل الاسم.');if(!confirm('اعتماد الاسم الجديد: '+name.trim()+'؟'))return;await api('/users/'+u.id+'/name',{name:name.trim()});await users();status('تم تصحيح الاسم وتوثيق العملية.');});button(td,u.role===1?'إلغاء الأدمن':'تعيين أدمن',async()=>{if(!confirm('تغيير صلاحية '+u.name+'؟ سيحتاج إلى تسجيل الدخول مجدداً.'))return;await api('/users/'+u.id+'/role',{role:u.role===1?0:1});await users();status('تم تغيير الصلاحية.');});button(td,'إعادة تعيين الدخول',async()=>{if(!confirm('إصدار كلمة مرور مؤقتة للحساب '+u.name+'؟'))return;const value=await api('/users/'+u.id+'/reset',{});status('كلمة المرور المؤقتة — احفظها وسلّمها لصاحب الحساب عبر قناة موثوقة؛ ستلزم بتغييرها عند الدخول:\n'+value.temporaryPassword);});});}
$('loginForm').addEventListener('submit',e=>{e.preventDefault();run(async()=>{await api('/login',{password:$('password').value,deviceId:crypto.randomUUID()});$('password').value='';$('login').classList.add('hidden');$('workspace').classList.remove('hidden');status('تم تسجيل الدخول.');await users();});});
$('users').onclick=()=>run(users);
$('activity').onclick=()=>run(async()=>{
  let before='',actor='',previous=[];
  const people=await api('/users');
  async function load(){
    const query=new URLSearchParams({limit:'100'});if(before)query.set('before',before);if(actor)query.set('actor',actor);
    const rows=await api('/activity?'+query);
    table(rows,[['name','المستخدم'],['action','العملية'],['target','المعرف'],['at','الوقت UTC']]);
    const controls=element('div');controls.className='actions';const select=element('select');select.setAttribute('aria-label','المستخدم');
    const all=element('option','جميع المستخدمين بمن فيهم المالك');all.value='';select.append(all);
    for(const person of people){const option=element('option',person.name);option.value=person.id;select.append(option);}select.value=actor;
    select.onchange=()=>{actor=select.value;before='';previous=[];run(load);};controls.append(select);
    button(controls,'تحديث الأحدث',async()=>{before='';previous=[];await load();});
    if(previous.length)button(controls,'الصفحة الأحدث',async()=>{before=previous.pop();await load();});
    if(rows.length===100)button(controls,'الصفحة الأقدم',async()=>{previous.push(before);before=String(rows.at(-1).id);await load();});
    $('result').prepend(controls);status('سجل العمليات • حتى 100 عملية في الصفحة');
  }
  await load();
});
function date(value){return value?new Date(value).toLocaleString('ar-SA-u-ca-gregory',{dateStyle:'medium',timeStyle:'short'}):'لا يوجد';}
async function accountSupport(user){
  const d=await api('/users/'+user.id+'/support'),area=$('result');
  area.replaceChildren(element('h2','فحص حساب: '+user.name));
  for(const [label,value]of [
    ['حالة الطلب',['بانتظار الموافقة','مقبول','مرفوض'][d.approval]??'غير معروفة'],
    ['الدخول موقوف',d.disabled?'نعم':'لا'],['يلزم تغيير كلمة المرور',d.mustChangePassword?'نعم':'لا'],
    ['الجلسات غير المنتهية',d.activeSessions],['آخر تجديد لتصريح العمل',date(d.lastLeaseVerifiedUtc)],
    ['انتهاء تصريح العمل النشط',date(d.leaseExpiresUtc)]])area.append(element('p',label+': '+value));
  area.append(element('p','عدد الجلسات لا يعني أن الأجهزة متصلة الآن. لا يمكن للدعم الاطلاع على التعديلات التي لم تُزامن من الجهاز.'));
  button(area,'إبطال جلسات الحساب',async()=>{
    if(!confirm('سيحتاج '+user.name+' إلى تسجيل الدخول مجدداً. لا يُحذف العمل، ويظل تصريح الجهاز الأوفلاين صالحاً حتى انتهائه المعروض. هل تريد إبطال الجلسات؟'))return;
    const result=await api('/users/'+user.id+'/revoke-sessions',{});await accountSupport(user);
    status('تم إبطال '+result.revoked+' جلسة وتوثيق العملية. تصريح الأوفلاين القائم لم يتغير.');
  });
  button(area,'العودة للمستخدمين',users);status('حالة الحساب وقت الفحص؛ الأوقات حسب توقيت جهازك.');
}
$('diagnostics').onclick=()=>run(async()=>{
  const d=await api('/diagnostics'),area=$('result');area.replaceChildren(element('h2','الدعم والتشخيص'));
  for(const[label,value]of [['قاعدة البيانات',d.database==='ready'?'متصلة':'غير متاحة'],['مجلد الملفات',d.storageAvailable?'موجود':'غير متاح'],['إعداد واتساب',d.whatsappConfigured?'موجود؛ يحتاج اختبار إرسال فعلي':'غير مكتمل'],['وقت السيرفر',date(d.utc)],['الإصدار',d.version]])area.append(element('p',label+': '+value));
  area.append(element('p','وجود مجلد الملفات لا يثبت سلامة جميع المرفقات أو اكتمال النسخ الاحتياطي. لفحص الدخول وتصريح العمل، افتح «فحص الحساب» من قائمة المستخدمين.'));
  const label=element('label','البحث بمعرّف التتبع'),search=element('input');search.maxLength=32;search.dir='ltr';search.autocomplete='off';label.append(search);area.append(label);
  const controls=element('div');controls.className='actions';area.append(controls);const incidents=element('section');area.append(incidents);let before='',trace='',previous=[];
  async function load(){
    const query=new URLSearchParams();if(before)query.set('before',before);if(trace)query.set('trace',trace);
    const result=await api('/support/incidents?'+query);incidents.replaceChildren(element('p','آخر '+result.capacity+' خطأ غير متوقع في هذه النسخة من السيرفر، منذ '+date(result.startedUtc)+'. تُفرغ هذه القائمة عند إعادة التشغيل؛ سجل عمليات المستخدمين مستقل عنها.'));
    const categories={'database':'قاعدة البيانات','storage':'تخزين الملفات','external-service':'خدمة خارجية','application':'التطبيق'};
    const grid=element('table'),head=element('tr');for(const title of ['الوقت','الفئة','معرّف التتبع'])head.append(element('th',title));grid.append(head);
    for(const entry of result.entries){const row=element('tr');row.append(element('td',date(entry.atUtc)),element('td',categories[entry.category]??'التطبيق'));const cell=element('td',entry.trace);cell.className='secret';row.append(cell);grid.append(row);}incidents.append(grid);
    if(!result.entries.length)incidents.append(element('p','لا توجد أخطاء مطابقة ضمن السجل الحالي.'));
    const paging=element('div');paging.className='actions';incidents.append(paging);
    if(previous.length)button(paging,'الأحدث',async()=>{before=previous.pop();await load();});
    if(result.entries.length===50)button(paging,'الأقدم',async()=>{previous.push(before);before=String(result.entries.at(-1).sequence);await load();});
  }
  button(controls,'بحث',async()=>{trace=search.value.trim();before='';previous=[];await load();});
  button(controls,'عرض أحدث الأخطاء',async()=>{trace='';search.value='';before='';previous=[];await load();});
  await load();status('التشخيص لا يعرض نص المستند أو محتوى الطلب أو كلمات المرور.');
});
$('logout').onclick=()=>run(async()=>{await api('/api/auth/logout',{},true);csrf='';$('workspace').classList.add('hidden');$('login').classList.remove('hidden');$('result').replaceChildren();status('تم تسجيل الخروج.');});
