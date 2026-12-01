"use strict";
const view = document.querySelector("#view"), nav = document.querySelector("#navigation"), notice = document.querySelector("#notice");
const modes = {exam:"Экзамен",practice:"Тренировка",essay:"Сочинение"};
let attempt, pos=0, busy=false, draftTimer, essayQueue=Promise.resolve(), refreshAt=0;
function el(tag, text, cls) {
  const n=document.createElement(tag);
  if(text != null) n.textContent=text;
  if(cls) n.className=cls;
  return n;
}
function warn(s){notice.textContent=s;notice.className=s?"error":"";}
function btn(text, action, cls) {
  const b=el("button",text,cls);
  b.onclick=()=>run(action);
  return b;
}
async function run(action){
  if(busy)return;
  busy=true;warn("");
  try{await action();}catch(e){warn(e.message);}finally{busy=false;}
}
async function api(path, body) {
  const options={credentials:"same-origin",cache:"no-store"};
  if(body!==undefined)Object.assign(options,{method:"POST",headers:{"Content-Type":"application/json","X-Study-Request":"1"},body:JSON.stringify(body)});
  const r=await fetch(path,options);
  if(!r.ok){
    if(r.status===401 && path.startsWith("/api/")) {loginScreen();throw Error("Введите токен для входа.");}
    if(r.status===409)throw Error("Попытка изменилась в другой вкладке. Обновите страницу.");
    throw Error(({401:"Токен недействителен или доступ отозван.",403:"Доступ запрещён.",429:"Слишком много запросов. Повторите через минуту."})[r.status] || "Не удалось выполнить операцию ("+r.status+").");
  }
  return r.headers.get("Content-Type")?.includes("json") ? r.json() : null;
}
function row(...items){const d=el("div",null,"actions");d.append(...items);return d;}
function heb(n){n.lang="he";n.dir="rtl";return n;}
function img(name,alt){const n=el("img");n.src="/api/image/"+name;n.alt=alt;return n;}
function loginScreen(){
  attempt=null;
  nav.replaceChildren();
  view.replaceChildren(el("p","Личный доступ","meta"),el("h1","Практикум иврита"));
  const form=el("form",null,"panel");
  form.method="post";
  const label=el("label","Токен доступа"), input=el("input");
  input.type="password";
  input.autocomplete="current-password";
  input.spellcheck=false;
  input.required=true;
  label.append(input);
  const submit=el("button","Войти","primary");
  submit.type="submit";
  form.append(el("h2","Вход в тренажёр"),el("p","Вставьте персональный токен, полученный при первом запуске."),label,submit);
  form.onsubmit=event=>{
    event.preventDefault();
    run(async()=>{
      const token=input.value.trim();
      input.value="";
      await api("/auth/login",{token});
      await home();
    });
  };
  view.append(form);
  input.focus();
}
async function home(){
  await flushEssay();
  const data=await api("/api/home");attempt=null;pos=0;nav.replaceChildren(btn("Выйти",async()=>{await api("/auth/logout",{});await loginScreen();}));
  view.replaceChildren(el("p","Иврит · Учебная коллекция","meta"),el("h1","ЯЭЛЬ. Вариант 2"),el("p","Две части на понимание иврита и отдельное письменное задание."));
  const active=data.past.find(x=>!x.finished);
  if(active){
    const box=el("section",null,"panel");box.append(el("h2","Незавершённая попытка"),el("p",label(active)),btn("Продолжить",()=>openAttempt(active.id),"primary"));view.append(box);
  }else{
    const grid=el("div",null,"grid");
    for(const section of [1,2]){
      const card=el("section",null,"panel");
      card.append(el("h2","Часть "+section),el("p","22 вопроса · 20 минут в режиме экзамена"),row(btn("Тренировка",()=>start("practice",section),"primary"),btn("Экзамен",()=>start("exam",section))));grid.append(card);
    }
    const essay=el("section",null,"panel");
    essay.append(el("h2","Сочинение"),el("p","Тема № 48 · 12–15 строк · 15 минут"),row(btn("Начать писать",()=>start("essay",1))));grid.append(essay);view.append(grid);
  }
  const history=data.past.filter(x=>x.finished);
  if(history.length){const box=el("section",null,"history");box.append(el("h2","История занятий"));for(const a of history)box.append(btn(label(a)+" · "+new Date(a.started.endsWith("Z")?a.started:a.started+"Z").toLocaleString("ru-RU"),()=>openAttempt(a.id)));view.append(box);}
  view.append(el("p","Источник заданий и ключей — Центр экзаменов и оценки Израиля (NITE). Русские пояснения подготовлены для занятий.","source"));
}
function label(a){return modes[a.mode]+(a.mode==="essay"?"":" · часть "+a.section);}
async function start(mode,section,retry){pos=0;attempt=await api("/api/start",{mode,section,retry});render();}
async function openAttempt(id){
  attempt=await api("/api/attempt/"+id);
  pos=Math.max(0,attempt.items.findIndex(q=>!q.choice));render();
}
async function mutation(action,body={}){
  const response=await api("/api/attempt/"+attempt.id+"/"+action,{index:pos,choice:0,revision:attempt.revision,...body});
  attempt=response;return response;
}
function essaySave(){
  clearTimeout(draftTimer);
  const box=document.querySelector("#essay");
  if(!box || attempt?.finished || box.value===attempt.essay)return essayQueue;
  const value=box.value, id=attempt.id;
  essayQueue=essayQueue.catch(()=>{}).then(async()=>{
    if(attempt?.id!==id || attempt.finished || value===attempt.essay)return;
    await mutation("save",{essay:value});
    const status=document.querySelector("#saved");if(status)status.textContent="Сохранено";
  });
  return essayQueue;
}
async function flushEssay(){await essaySave();}
async function finish(){
  if(!confirm("Завершить попытку и сохранить результат?"))return;
  await flushEssay();await mutation("finish");render();
}
function render(){
  const a=attempt;warn("");nav.replaceChildren(btn("К занятиям",home));view.replaceChildren();
  const top=el("div",null,"row"),clock=el("span",null,"meta");clock.id="clock";
  top.append(el("p",a.finished?"Завершено":label(a),"meta"),clock);view.append(top);
  view.append(el("h1",a.mode==="essay"?"Сочинение":"Часть "+a.section));
  if(a.finished && a.items.length){
    const pct=a.score*100/a.items.length;
    view.append(el("p","Правильных ответов: "+a.score+" из "+a.items.length+" · "+pct.toFixed(1)+" %"+(a.mode==="exam"?(pct>=80?" · Порог 80 % пройден":" · Ниже порога 80 %"):""),"feedback"));
    if(a.score<a.items.length)view.append(btn("Повторить ошибки",()=>start("practice",a.section,a.id)));
  }
  if(a.mode==="essay"){
    const panel=el("section",null,"panel");panel.append(el("p","Тема 48 · Напишите 12–15 строк на иврите."),img("essay",a.essayPrompt ?? "Тема сочинения № 48 на иврите"));
    const area=heb(el("textarea"));area.id="essay";area.maxLength=8000;area.value=a.essay;area.readOnly=a.finished;area.setAttribute("aria-label","Текст сочинения на иврите");
    const saved=el("small",a.finished?"Текст сохранён для ручной проверки.":"Черновик сохраняется автоматически.");saved.id="saved";
    area.oninput=()=>{saved.textContent="Сохранение…";clearTimeout(draftTimer);draftTimer=setTimeout(()=>essaySave().catch(e=>warn(e.message)),300);};
    panel.append(area,saved);view.append(panel);
  }else{
    const q=a.items[pos], panel=el("section",null,"panel");
    panel.append(el("p",q.topic+" · Задание "+q.number+" · "+(pos+1)+" из "+a.items.length,"meta"));
    if(q.passage){const d=el("details");d.open=true;d.append(el("summary","Текст для чтения"),img(q.passage,q.passageText));panel.append(d);}
    panel.append(heb(el("h2",q.stem,"stem")));
    const options=heb(el("div",null,"options"));
    q.options.forEach((option,i)=>{
      const number=i+1;const b=btn("",async()=>{await mutation("save",{choice:number});render();});
      b.append(el("b",number),el("span",option));b.setAttribute("aria-pressed",String(q.choice===number));
      if(q.key===number)b.className="correct";else if(q.choice===number)b.className=q.key?"wrong":"selected";
      b.disabled=a.finished || !!q.key;options.append(b);
    });panel.append(options);
    if(q.key)panel.append(el("p",(q.choice===q.key?"Верно. ":"Правильный вариант — "+q.key+". ")+q.explanation,"feedback"));
    const original=el("details");original.append(el("summary","Оригинал · стр. "+q.page),img(q.image,"Оригинальная формулировка и варианты на иврите"));panel.append(original);
    const back=btn("Назад",()=>{pos--;render();}),next=btn("Дальше",()=>{pos++;render();},"primary");back.disabled=pos===0;next.disabled=pos===a.items.length-1;
    panel.append(row(back,next));view.append(panel);
  }
  if(!a.finished)view.append(btn("Завершить",finish));
  tick();
}
function tick(){
  const d=document.querySelector("#clock");if(!d || !attempt?.deadline || attempt.finished)return;
  const raw=attempt.deadline,seconds=Math.max(0,Math.ceil((Date.parse(raw.endsWith("Z")?raw:raw+"Z")-Date.now())/1000));
  d.textContent=Math.floor(seconds/60)+":"+String(seconds%60).padStart(2,"0");
  if(!seconds && Date.now()>refreshAt && !busy){
    refreshAt=Date.now()+3000;run(async()=>{attempt=await api("/api/attempt/"+attempt.id);if(attempt.finished)render();});
  }
}
setInterval(tick,1000);
async function recheck(){
  if(!nav.childElementCount || busy)return;
  try{await api("/api/session");}catch(e){warn(e.message);}
}
setInterval(recheck,30000);
window.addEventListener("focus",recheck);
run(async()=>{const r=await fetch("/api/home",{cache:"no-store"});if(r.status===401)await loginScreen();else await home();});
