// Exercise timing and UI sequencing without a Jellyfin account or remote services.
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {runInNewContext} from 'node:vm';

const code = readFileSync(new URL('../AnimeSyncarr/ratings.js',import.meta.url),'utf8');
class Node {
    children = [];
    selectedIndex = 0;
    add(el) { this.append(el); }
    append(...nodes) { this.children.push(...nodes); for (const n of nodes) n.parentNode=this; }
    attachShadow() { return this.shadow = new Node(); }
    replaceChildren(...nodes) { this.children = []; this.append(...nodes); }
    remove() { this.parentNode = null; }
    setAttribute() {}
    addEventListener() {}
}
const flush = () => new Promise(resolve => setImmediate(resolve));
async function fixture({episodes=true,seasons=true,outro=false,marker=93,canFinish=true,score=0}={}) {
    let tick, panel, complete=false, checks=0;
    const timers = new Map(), sent=[];
    const body = new Node();
    const video = {readyState:4, currentTime:0, currentSrc:'blob:sample'};
    const data = () => ({
        Id:'01'.repeat(16),SeasonId:'02'.repeat(16),Enabled:true,RunTimeTicks:1e9,Threshold:85,
        Prompts:{Episodes:episodes,Seasons:seasons,BeforeOutro:outro},
        Season:{Complete:complete,Parts:[{Key:'mapping',Name:'Example',First:13,Count:8,Score:0}]},
        Targets:[{Key:'mapping',Episode:8,Number:20,Score:score}],CanFinish:canFinish
    });
    const client = {
        getCurrentUserId:()=> '09'.repeat(16),getUrl:path=>'https://jellyfin.test/'+path,
        async ajax({url,data:body}) {
            if (url.includes('MediaSegments')) return {Items:marker?[{Type:'Outro',StartTicks:marker*1e7}]:[]};
            if (url.includes('/Season/')) checks++;
            if (body) sent.push(JSON.parse(body));
            return data();
        }
    };
    runInNewContext(code,{
        window:{ApiClient:client},location:{hash:'',href:'https://jellyfin.test/web/',origin:'https://jellyfin.test'},
        document:{body,createElement:()=>new Node(),querySelector:()=>video,addEventListener(){}},
        URL,URLSearchParams,Option:class {},setInterval:f=>{tick=f;},
        setTimeout:(f,ms)=>{timers.set(f,ms);return f;},clearTimeout:f=>timers.delete(f)
    });
    async function step(seconds,wait=0) {
        video.currentTime=seconds;
        tick();
        for (const [f,ms] of [...timers]) if (ms<=wait) {timers.delete(f);f();}
        await flush();
        panel=body.children.at(-1);
    }
    await step(5,900);
    const card = () => panel?.parentNode && panel.shadow.children[1];
    return {step,sent,checks:()=>checks,complete:()=>{complete=true;},title:()=>card()?.children[0].children[0].textContent,
        skip:()=>card().children[0].children[1].onclick(),pick:n=>card().children[3].children[n-1].onclick()};
}
const f=await fixture();
await f.step(79.9);
assert.ok(!f.title());
await f.step(80);
assert.equal(f.title(),'Rate episode 20');
await f.pick(8);
assert.deepEqual(f.sent,[{Key:'mapping',Episode:8,Score:8}]);
await f.step(81,850);
assert.ok(!f.title());
await f.step(85);
assert.ok(!f.title());
f.complete();
await f.step(90,2000);
assert.equal(f.title(),'Rate season');
await f.pick(10);
assert.equal(f.sent[1].Episode,0);
const outro=await fixture({outro:true,canFinish:false});
await outro.step(87.9);
assert.ok(!outro.title());
await outro.step(88);
assert.equal(outro.title(),'Rate episode 20');
outro.skip();
await outro.step(99);
assert.ok(!outro.title());
assert.equal(outro.checks(),0);
const fallback=await fixture({outro:true,marker:0});
await fallback.step(80);
assert.equal(fallback.title(),'Rate episode 20');
fallback.complete();
await fallback.step(91);
fallback.skip();
assert.equal(fallback.title(),'Rate season');
const silent=await fixture({episodes:false,seasons:false});
silent.complete();
await silent.step(99);
assert.ok(!silent.title());
const seasonOnly=await fixture({episodes:false});
seasonOnly.complete();
await seasonOnly.step(90);
assert.equal(seasonOnly.title(),'Rate season');
const rated=await fixture({score:7,seasons:false});
await rated.step(95);
assert.ok(!rated.title());
console.log('PASS web prompts, episode offsets, timing, outro fallback, toggles, queue and completion checks');
