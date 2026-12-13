// Runs the dashboard handlers against a small offline form and API fixture.
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {runInNewContext} from 'node:vm';
const html = readFileSync(new URL('../AnimeSyncarr/dashboard.html', import.meta.url), 'utf8');
const fields = new Map();
const field = id => fields.get('#as-' + id);
const notices = {};
for (const [tag, id] of html.matchAll(/<[^>]+id="(as-[^"]+)"[^>]*>/g)) {
    fields.set('#' + id, {
        value: tag.match(/value="([^"]*)"/)?.[1] ?? '',
        addEventListener(name, handler) { this[name] = handler; },
        replaceChildren() {}, append() {}, reset() {}, focus() {}
    });
}
const page = {
    querySelector: key => key === 'output' ? notices : fields.get(key),
    addEventListener() {}
};
const opened = [], sent = [];
const userId = '01'.repeat(16);
let profile = '', failure, report, reviewButton;
const api = {
    getUrl: path => path,
    ajax: async options => {
        if (options.type === 'POST') sent.push([options.url, JSON.parse(options.data)]);
        if (failure) throw failure;
        if (options.url.endsWith('/Settings')) profile = JSON.parse(options.data).User;
        if(options.url.endsWith('/Discovery')) return {Report:report,Libraries:[{Id:'lib',Name:'Anime'}]};
        return {User:profile,Users: [{Id:userId,Name:'Admin'}], Titles: [], Threshold: 85};
    }
};
runInNewContext(html.split('<script type="text/javascript">')[1].split('</script>')[0], {
    window: {open: url => opened.push(new URL(url))},
    document: {querySelector: () => page, createElement: tag => {
        const element = {append() {}};
        if (tag === 'button') reviewButton = element;
        return element;
    }},
    Option: class {}, ApiClient: api, URL, URLSearchParams, crypto, clearTimeout, setTimeout
});
async function submit(id) {
    field(id).submit({preventDefault() {}});
    await new Promise(resolve => setImmediate(resolve));
}
await submit('mal-start');
assert.match(notices.textContent,/Save tracking/);
assert.equal(opened.length,0);
field('user').value=userId;
field('threshold').value='85';
field('live').checked=true;
field('live').disabled=true;
field('episode-pop').checked=true;
field('season-pop').checked=false;
field('timing').value='outro';
await submit('settings');
assert.deepEqual(sent.pop(),['AnimeSyncarr/Settings',{User:userId,Threshold:85,Live:false,Prompts:{Episodes:true,Seasons:false,BeforeOutro:true}}]);
assert.equal(field('live').disabled,true);
assert.match(notices.textContent,/Tracking saved/);
assert.equal(field('library').value,'lib');
field('auto').checked=true;
field('history').checked=false;
report = {Busy:false,Review:[{Season:'sample',Name:'Sample',Reason:'Check part',Ani:159322,Mal:53998,First:14,Count:13}]};
await submit('discover');
assert.equal(reviewButton.textContent,'Review');
await reviewButton.onclick();
assert.deepEqual(['first','count','mal','ani'].map(id=>field(id).value),[14,13,53998,159322]);
assert.equal(field('map').hidden,false);
report=undefined;
console.log('PASS split-season review fields');
assert.deepEqual(sent.pop(),['AnimeSyncarr/Discovery',{User:userId,Library:'lib',Automatic:true,Import:false}]);
field('aid').value = ' 12345 ';
await submit('ani-start');
assert.equal(opened.pop().href,'https://anilist.co/api/v2/oauth/authorize?client_id=12345&response_type=token');
for (const address of ['https://anilist.co/api/v2/oauth/pin', 'http://127.0.0.1:48539/anilist']) {
    field('token').value = address + '#access_token=fake%2Btest&token_type=Bearer';
    await submit('ani-link');
    assert.deepEqual(sent.pop(), ['AnimeSyncarr/Connect/ani', {Token:'fake+test'}]);
    assert.equal(field('token').value,'');
}
field('token').value='https://example.org/#access_token=fake';
await submit('ani-link');
assert.equal(sent.length,0);
field('mid').value='12345';
await submit('mal-start');
assert.equal(opened.length,0);
assert.match(notices.textContent,/32-character/);
const client = 'a'.repeat(32);
field('mid').value = ' ' + client + ' ';
await submit('mal-start');
const mal = opened.pop();
assert.equal(mal.origin + mal.pathname,'https://myanimelist.net/v1/oauth2/authorize');
const args = mal.searchParams;
const redirect = args.get('redirect_uri');
assert.equal(redirect,'http://127.0.0.1:48539/callback');
assert.equal(args.get('client_id'),client);
assert.equal(args.get('code_challenge_method'),'plain');
assert.match(args.get('code_challenge'),/^[a-f0-9]{64}$/);
assert.match(args.get('state'),/^[a-f0-9]{64}$/);
for (const raw of [redirect, redirect+'?code=fake&state=wrong']) {
    field('url').value = raw;
    await submit('mal-link');
    assert.equal(sent.length,0);
}
const valid=redirect+'?code=fake%2Bcode&state='+args.get('state');
field('url').value=valid;
await submit('mal-link');
assert.deepEqual(sent.pop(),['AnimeSyncarr/Connect/mal',{Client:client,Code:'fake+code',Verifier:args.get('code_challenge')}]);
assert.equal(field('url').value,'');
field('url').value=valid;
await submit('mal-link');
assert.equal(sent.length,0);
failure={status:400,json:async()=>({AnimeSyncarrError:'malGrant',raw:'NEVER_PRINT'})};
await submit('mal-start');
const next=opened.pop();
field('url').value=redirect+'?code=fake&state='+next.searchParams.get('state');
await submit('mal-link');
assert.match(notices.textContent,/Connect MAL .*400.*fresh authorization/);
assert.doesNotMatch(notices.textContent,/NEVER_PRINT/);
failure={status:503,json:async()=>({animeSyncarrError:'write'})};
await submit('settings');
assert.match(notices.textContent,/Save tracking .*503.*write access/);
failure={status:403,json:async()=>({AnimeSyncarrError:'NEVER_PRINT'})};
await submit('settings');
assert.match(notices.textContent,/Access denied/);
assert.doesNotMatch(notices.textContent,/NEVER_PRINT/);
console.log('PASS first save, connection errors, redaction, authorization URLs, PKCE, state and replay checks');
