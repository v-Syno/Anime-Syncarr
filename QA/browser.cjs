// Optional end-to-end test against Smoke.ps1's disposable loopback server only.
const assert = require('node:assert/strict');
const {chromium} = require(process.env.SYNCARR_QA_PLAYWRIGHT || 'playwright-core');
const [base,season,episode] = process.argv.slice(2);
assert.match(base,/^http:\/\/127\.0\.0\.1:\d+$/);
const pw = process.env.SYNCARR_QA_PASSWORD;
delete process.env.SYNCARR_QA_PASSWORD;
(async () => {
    const browser = await chromium.launch({channel:'msedge',headless:true});
    const page = await browser.newPage({viewport:{width:1366,height:768}});
    page.setDefaultTimeout(18000);
    try {
        page.on('response', r => {
            const path = new URL(r.url()).pathname;
            if (path.startsWith('/AnimeSyncarr/Web/')) console.log(path.split('/')[3],r.status());
        });
        page.on('pageerror', e => console.log('client exception',e.name));
        await page.goto(base+'/web/index.html');
        await page.locator('.btnManual:visible,#txtManualName:visible').first().waitFor();
        await page.waitForTimeout(1200);
        if (!(await page.locator('#txtManualName').isVisible())) await page.locator('.btnManual:visible').first().click();
        await page.locator('#txtManualName').fill('SyncTest');
        await page.locator('#txtManualPassword').fill(pw);
        await page.locator('#txtManualPassword').press('Enter');
        await page.waitForURL(/#\/home/);
        await page.waitForTimeout(1200);
        await page.goto(base+'/web/index.html#/details?id='+season);
        const rate = page.locator('#animeSyncarrRateSeason');
        const theme = process.env.SYNCARR_QA_THEME;
        if (theme) {
            const css = require('node:fs').readFileSync(theme,'utf8').replace(/url\([^)]+\)/gi,'none');
            await page.addStyleTag({content:css+'\n:root{--darkerGradientPoint:#080812;--lighterGradientPoint:#151024;--uiAccentColor:rgb(139, 92, 246);--appBarHeight:5em;--itemOriginalTitleVisibility:block;--criticsRatingVisibility:block;--clearLogoVisibility:block;}'});
            await rate.waitFor();
            assert.equal(await rate.evaluate(b=>getComputedStyle(b).backgroundColor),'rgb(139, 92, 246)');
        }
        await rate.click();
        const prompt = page.locator('#animeSyncarrRating');
        assert.equal(await prompt.locator('strong').innerText(),'Rate episode 1');
        assert.equal(await prompt.locator('option').count(),3);
        if (theme) {
            const gradient = await prompt.locator('section').evaluate(s=>getComputedStyle(s).backgroundImage);
            assert.ok(gradient.includes('rgb(21, 16, 36)') && gradient.includes('rgb(8, 8, 18)'));
            await page.screenshot({path:'theme-season.png'});
        }
        await prompt.getByText('Close',{exact:true}).click();
        await prompt.waitFor({state:'detached'});
        console.log('PASS season button with no early season score');
        await page.goto(base+'/web/index.html#/details?id='+episode);
        await page.waitForTimeout(1500);
        await page.locator('.itemDetailPage:not(.hide) :is(.btnPlay,.btnReplay):visible').first().click();
        const video = page.locator('video.htmlvideoplayer');
        await video.waitFor({state:'attached'});
        await page.waitForFunction(() => document.querySelector('video.htmlvideoplayer')?.currentTime > 0);
        await video.evaluate(v => { v.currentTime = v.duration * .73; });
        await page.waitForTimeout(2500);
        assert.equal(await prompt.count(),0);
        await video.evaluate(v => { v.currentTime = v.duration * .81; });
        assert.equal(await prompt.locator('strong').innerText(),'Rate episode 1');
        if (theme) await prompt.locator('section').screenshot({path:'episode-prompt.png'});
        await prompt.getByRole('button',{name:'7 out of 10',exact:true}).click();
        await prompt.getByText('Saved 7/10').waitFor();
        await prompt.waitFor({state:'detached'});
        await page.waitForTimeout(1200);
        assert.equal(await prompt.count(),0);
        console.log('PASS real playback below and above 80%, episode score and dismissal');
        await video.evaluate(v => { v.currentTime = v.duration * .90; });
        assert.equal(await prompt.locator('strong').innerText({timeout:32000}),'Rate season');
        if (theme) await prompt.locator('section').screenshot({path:'season-prompt.png'});
        await prompt.getByRole('button',{name:'9 out of 10',exact:true}).click();
        await prompt.getByText('Saved 9/10').waitFor();
        console.log('PASS season popup after watching the final missing episode');
    } catch(e) {
        console.log('Failed at',new URL(page.url()).hash.split('?')[0],e.message.split('\n')[0].slice(0,130));
        console.log((await page.locator('body').innerText()).slice(0,300));
        await page.screenshot({path:'browser-error.png'});
        process.exitCode = 1;
    } finally {
        await browser.close();
    }
})();
