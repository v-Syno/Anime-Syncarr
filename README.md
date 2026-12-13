# Anime Syncarr

A Jellyfin 12.4 server plugin that sends anime progress, completion dates and title scores to **MyAnimeList**, **AniList**, or both. It tracks one Jellyfin user. Rate episodes from the player or a season page in Jellyfin Web. The administrator dashboard handles setup and provides another way to rate.

If your player offers the next episode during the credits, Jellyfin may leave the current episode unfinished. Anime Syncarr listens while you watch. With the default threshold, reaching **20:24 of a 24-minute episode** counts even if you skip the outro and Jellyfin never sets the watched tick.

[Latest release](https://github.com/v-Syno/Anime-Syncarr/releases/latest) · [Repository manifest](https://raw.githubusercontent.com/v-Syno/Anime-Syncarr/main/manifest.json) · [Report an issue](https://github.com/v-Syno/Anime-Syncarr/issues)

## Install from the Jellyfin catalog

1. Sign in to Jellyfin Web as an administrator. Open **Dashboard → Plugins → Repositories** and add a repository.
2. Name it **Anime Syncarr** and paste this URL into the repository URL field.

   ```text
   https://raw.githubusercontent.com/v-Syno/Anime-Syncarr/main/manifest.json
   ```

3. Save, open the **Catalog**, select **Anime Syncarr** under **General** and install it.
4. Restart Jellyfin. Open **Dashboard → Plugins → My Plugins → Anime Syncarr** and choose its settings page.

The first release targets **Jellyfin Server 12.4** and .NET 10. Older Jellyfin releases are unsupported. You only need the .NET SDK if building from source.

<details>
<summary>Manual installation</summary>

Download the plugin ZIP and SHA256SUMS from the [release page](https://github.com/v-Syno/Anime-Syncarr/releases). Verify the ZIP using `Get-FileHash` on Windows or `sha256sum` on Linux. Stop Jellyfin and extract the DLL directly into a new directory named `Anime Syncarr_0.3.0.0` under Jellyfin's plugins folder. Restart Jellyfin. Avoid keeping a second copy of the DLL in a different plugin folder.

</details>

## First sync

**Live sync starts off.** Save the tracking user before authorizing either service. From version 0.1.2.0 the switch stays disabled until an account is linked. A first save always stores your user and threshold with remote writes paused. You can test local tracking before giving the plugin access to a list.

1. Select your Jellyfin user. Start with **85%** and choose **Save tracking**. Lower the threshold if the next-episode prompt appears earlier.
2. Connect one or both services using the instructions below. Linking or disconnecting either account pauses live writes to both services.
3. In **Library scan**, choose your Anime library. Enable **Automatically check new shows and metadata changes** to keep discovering new titles.
4. Choose **Import watched ticks for newly mapped seasons** if you want existing Jellyfin watches included. Click **Scan & map**. Keep Live sync off for the initial review.
5. Use **Verify IDs** to read the linked titles, episode counts and existing progress. This makes a read-only request even while live sync is off. Check the title and account names carefully. A matching count alone cannot identify an anime.
6. Play a mapped episode past the threshold or mark one watched. Press **Refresh** in **Progress & ratings** to check the result.
7. Enable **Live sync** and save. This sends queued updates, including imported history and any eligible title scores. Confirm the first result on the service before adding more titles.

## Automatic library scanning

A one-time setup covers both existing shows and future additions. The plugin reads Jellyfin's indexed metadata under the selected tracking user. Select one Jellyfin library. A separate Anime library keeps the search limited to anime. A directory inside a larger TV library is not a separate scan scope.

1. Let Jellyfin finish its normal library scan and metadata refresh. Check **Edit metadata** on a series for AniList, MyAnimeList or TheTVDB external IDs. Installed providers may need to be enabled in that library's settings. If older titles lack IDs, refresh missing metadata first.
2. Choose **Library scan → Scan & map**. It runs in the background. You can leave the page and return, or use **Check scan** for results. **Review** opens a prefilled manual form for unresolved seasons.
3. Automatic mode starts a scan after server startup, about one minute after new items or series/season metadata changes settle, and every six hours as a fallback. Change the options and click **Scan & map** to save them. **Stop automatic scans** leaves your mappings and separate Live sync setting in place.

**How matching works**

- The scanner uses season IDs and checks for a TVDB season match. Series-level AniList and MyAnimeList IDs apply to season 1 only. A TVDB series ID is paired with its season number using [animap](https://github.com/cplieger/animap). The scanner accepts consecutive one-to-one episode ranges and can map clearly separated parts of a single season.
- The scanner checks numeric IDs against [AniList's public media catalog](https://docs.anilist.co/reference/object/page) in batches for the matching AniList and MAL IDs and the full episode count. An incomplete local season can qualify. A 12-episode title stays at 12 even if only episode 1 is on disk.
- A Jellyfin season ID can refer to a film or the previous season. To override it, the scanner requires a TVDB season match and a matching AniList English or romaji title, checked locally. It ignores case, spaces and punctuation and recognizes a Roman numeral before a subtitle as the matching season number. It never searches by title alone or automatically maps a movie.
- When TVDB has an explicit start followed by estimated episodes, a single entry can qualify with a matching ID or season title and a confirmed AniList total covering the range. Estimated split boundaries, gaps, duplicates and unresolved conflicts stay in **Review**.
- Scan results list existing mappings, exclusions and seasons without local numbered episodes separately. A season can add several mappings. **Review** shows the local episode range and a reason when available. Choose a candidate to prefill its first episode, total and service IDs, then verify them before saving. Split seasons can have several candidates.
- To retry after updating from 0.2.0.0, restart Jellyfin, refresh Jellyfin Web and run **Scan & map** on the same library. If you already saved an incorrect mapping, pause Live sync and record local ratings before removing it. Use **Add a title manually** to replace it because removed seasons are excluded from discovery.
- Existing mappings and ratings stay intact. Removing a mapping excludes that season from future automatic discovery. You can still add it manually. The profile limit is 1,000 mappings.
- History import applies only to new mappings. For a previously mapped season, use **Rescan watched**. A full import can queue completion with the server's current date. With Live sync enabled, imported watches can update your lists immediately.

### Example for Made in Abyss

For *The Golden City of the Scorching Sun*, TVDB series 326109 season 2 maps to [MAL 41084](https://myanimelist.net/anime/41084) and [AniList 114745](https://anilist.co/anime/114745/). Use first episode **1** and full count **12** with standard numbering. [MAL 36862](https://myanimelist.net/anime/36862) is the film *Dawn of the Deep Soul*.

**Metadata and privacy**

Discovery is opt-in. Jellyfin downloads the public [animap v2 dataset](https://github.com/cplieger/animap/releases/latest) from GitHub when TVDB matches are needed and caches its index in memory for up to a day. Credit to [animap and its data contributors](https://github.com/cplieger/animap/blob/main/THIRD_PARTY_NOTICES.md). The source database uses [ODbL 1.0](https://opendatacommons.org/licenses/odbl/1-0/) and its contents use [DbCL 1.0](https://opendatacommons.org/licenses/dbcl/1-0/). The dataset is downloaded separately and is not bundled with the plugin. Discovery sends public numeric anime IDs to AniList without account credentials, library names, paths or watch history. Live list sync uses your linked accounts separately.

## Connect services

### AniList

1. Create a client in [AniList developer settings](https://anilist.co/settings/developer). Use the following redirect URL for the [PIN flow](https://docs.anilist.co/guide/auth/).

   ```text
   https://anilist.co/api/v2/oauth/pin
   ```

2. Sign in to AniList in the same browser. In the plugin, expand **AniList**, enter the numeric **application** ID from developer settings and select **Authorize AniList**. A user ID or anime ID can produce a 404.
3. Approve access on AniList. Paste the displayed access token into the plugin's password field and select **Connect**. Confirm your username.
4. Reconnect when AniList's token expires. The PIN flow has no refresh token.

**If AniList returns 404** check that the application exists and its redirect URL exactly matches the value above with no trailing punctuation. If the failure happens after you approve access and the address contains `#access_token=`, paste the full PIN page address in the plugin's token field. Version 0.1.1.0 can extract the token locally.

If the PIN page still fails after approval, try saving this alternative redirect in AniList developer settings, then authorize again.

```text
http://127.0.0.1:48539/anilist
```

A connection error at that address is expected. Copy the whole returned address including the fragment after `#` and paste it in the **AniList** field. Only the token is sent to Jellyfin. Do not share that address.

### MyAnimeList

1. Create a public client of type **Other** in [MAL API settings](https://myanimelist.net/apiconfig). Register this exact redirect URI.

   ```text
   http://127.0.0.1:48539/callback
   ```

2. Sign in at [MyAnimeList](https://myanimelist.net/) in the same browser. Expand **MyAnimeList**, enter the **32-character Client ID** from that MAL app and select **Authorize MAL**. Keep the plugin tab open. If a browser username/password dialog keeps appearing, cancel it. Check the client ID, the app status and the redirect URI in MAL API settings. The plugin requires a public client. Never use your account ID, AniList client ID or a client secret here.
3. Approve access. The browser returns to a loopback address and may display a connection error. The plugin does not start a local listener. **Copy the complete address** from the address bar, including the code and state, into the plugin's callback field.
   The returned address looks like `http://127.0.0.1:48539/callback?code=…&state=…`. Only the registration field uses the bare URI. See the [MAL authorization reference](https://myanimelist.net/apiconfig/references/authorization).

4. Click **Connect** within ten minutes and confirm the username. The plugin uses a one-time PKCE verifier and refreshes the MAL access token before a queued write when needed. An expired or revoked refresh token requires reconnecting.

Use HTTPS for Jellyfin when sending credentials across a network. The loopback address above belongs to the MAL authorization flow only. Never paste a password, token, callback URL or client secret into an issue.

## Mapping seasons and split releases

Each mapping associates a range within **one Jellyfin season** with one anime entry per selected service. Enter the **full** count for that entry, even if some episodes have yet to arrive in your library.

| Jellyfin numbering | First local episode | Count | Service entry |
| --- | ---: | ---: | --- |
| Season 1, episodes 1–12 | 1 | 12 | First part, episodes 1–12 |
| Season 1, episodes 13–24 | 13 | 12 | Second part, episodes 1–12 |
| Season 2, episodes 1–10 | 1 | 10 | Sequel, episodes 1–10 |

For the second mapping, local episode 15 sends progress 3. Each range needs its own service ID. Overlapping ranges and repeated service IDs are rejected. A file tagged by Jellyfin as multiple episodes counts for its entire range once it reaches the threshold. Specials outside the mapped range are ignored.

This release handles numbered TV episodes. It cannot merge several Jellyfin seasons into one service entry or track standalone movies. If the services group a title differently, use the service whose grouping matches the mapping.

## What happens during playback

| Event | Behavior |
| --- | --- |
| Player reports progress or stops | Counts the episode once the reported position reaches your threshold. Seeking forward can count. Jellyfin's own watched event also counts. |
| You tick an episode watched | Records it immediately, even without playing it. |
| You untick an episode | Removes the local observation. Existing remote progress and completed status are preserved. |
| You watch episodes out of order | Sends the highest observed non-final episode. The plugin keeps an independent set of watched episode numbers. |
| You watch the finale with gaps | Holds the final number to avoid an accidental completion. The dashboard lists missing episodes. |
| The last gap closes | Records the Jellyfin server's local date and queues completion. The date survives a delayed retry. A full history import uses the import date. |
| The provider reports a different count | Blocks updates for that service. If the total is unknown, final completion waits for confirmation. |
| A service is unavailable | Saves pending work across restarts and retries with increasing delays. Use **Retry** after fixing an error. |

The worker checks for pending changes every three seconds. Network requests, retries and other queued titles can add delay. It reads each remote entry before updating and preserves higher progress and existing finish dates. This is a one-way sync from Jellyfin. It leaves Jellyfin's watched flags and resume points alone. There is no rewatch counter or reverse import from external lists.

Set the server or container timezone to your local timezone if the date near midnight matters. The plugin uses the server clock.

## When a watched tick does not appear on your lists

1. Confirm **Live sync enabled** under Tracking. Connecting either account pauses both services. Check the account names and IDs before turning live sync back on and saving.
2. Use the same Jellyfin user selected under Tracking to mark an episode watched. Open Anime Syncarr and press **Refresh**. The latest manual tick appears under **Add a title**. This diagnostic is kept in memory for the selected user until a newer tick or a server restart. It can show an unmapped, non-anime episode. No unassigned title is sent to a service.
3. If the tick is unmapped, choose **Map this season**, enter the full episode count and both service IDs, and select **Include existing Jellyfin watched ticks**. If it is already mapped, use **Rescan watched** on that title to merge older watched ticks and queue a fresh remote check. This preserves threshold-based watches, ratings and finish dates.
4. Check **Progress & ratings** again after a few seconds. Each service reports paused, queued, synced, already ahead, already completed or an error. **Verify IDs** reads remote progress without changing it. The finale is held while earlier episodes are missing.

## Ratings

| Episode prompt | Season prompt |
| --- | --- |
| ![Episode rating with a 1–10 scale and Skip button](docs/episode-prompt.png) | ![Season rating after the last missing episode](docs/season-prompt.png) |

### During playback

Update the plugin, restart Jellyfin and hard-refresh Jellyfin Web. Sign in as the tracking user. Under **Dashboard → Plugins → Anime Syncarr → Tracking**, change the **Jellyfin Web ratings** options and choose **Save tracking**. Both popups start enabled. Changes apply from the next playback.

- **Episode popup** offers a 1–10 score for an unrated episode. Choose **At 80% watched** (default) or **5 seconds before the outro**. The latter reads Jellyfin's Outro media segment, including markers supplied by compatible plugins. If no usable marker is available, it falls back to 80%. The timing does not change **Watched at (%)**. Choosing a score never marks anything watched.
- **Season popup** waits for the server to confirm every episode across all mapped parts is watched. The count comes from each mapping. If a numbered local episode is outside all mapped ranges, finish mapping the season first. Eight watched episodes finish an eight-episode season. Eight episodes on disk out of twelve cannot finish a twelve-episode season. Watching a missing episode last can also trigger the prompt. Split releases offer a separate score for each unrated service entry.
- Select a number to save immediately or choose **Skip**. The prompt leaves playback running and closes automatically after 20 seconds unless you interact with it. If both ratings are due, the second waits for the first. Scans and manual watched ticks without an active web player do not open popups.

### From a season page

Open a mapped season and select **★ Rate season** beside the playback controls. Select an episode to add or change its score. When every mapped episode is watched, the selector also offers the season or its individual part ranges. This button works with either popup turned off.

Episode ratings stay local. A completed title's score goes to the connected services with Live sync enabled. An 8 sends 8 to MAL and a raw 80/100 to AniList. To rate from the administrator dashboard, open **Progress & ratings**, press **Refresh**, choose an episode or a finished mapping's **Whole title**, select **1–10** and click **Rate**.

### Client support and themes

These controls run in the Jellyfin Web client served by the plugin's Jellyfin server. A small bundled script is included in the HTML response in memory. No web files are edited on disk. Native players, external players, casting and separately hosted web apps do not receive this overlay. Browser modes that display only the video surface can hide HTML controls. Use the season page or dashboard for those sessions.

ElegantFin users can keep their existing custom CSS. The popup inherits `--uiAccentColor`, `--darkerGradientPoint`, `--lighterGradientPoint` and `--appBarHeight`. Its styles are scoped so they leave wallpapers, navigation and other plugins' controls alone. Anime Syncarr makes no theme downloads.

## Privacy and recovery

- Only the selected user's mapped episodes are tracked. The web rating endpoints allow the signed-in tracking user to read and score accessible mappings. They do not grant access to administrative settings. To switch users, disconnect accounts and remove existing mappings first. Removing a mapping clears its local history and scores. It leaves external entries alone.
- The server stores a protected profile and its key ring under `AnimeSyncarr` in Jellyfin's data directory. Protect and back up that whole directory together. Anyone with access to both the key ring and profile may be able to recover the tokens. A damaged profile disables tracking to prevent accidental replacement.
- Credentials are excluded from the dashboard status response. Account requests use fixed HTTPS endpoints with redirects disabled. The public TVDB cross-reference download follows HTTPS redirects only to allowlisted GitHub hosts. It does not send media files to either service.
- Disconnecting clears the local service credentials and pauses sync. Revoke access in the provider's account settings to invalidate an issued token. Before uninstalling permanently, disconnect both accounts and retain or remove the plugin data directory according to your backup needs.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Save tracking and Connect MAL both fail on 0.1.1.0 | Leave Live sync off, select the Jellyfin user, then save. Authorize MAL again with a fresh code. Update to 0.1.2.0 or later to see specific errors. |
| Save tracking reports a write error | Check available space and the Jellyfin service account's write permissions on its AnimeSyncarr data and keys folders. |
| MAL rejects an authorization code | Start a new authorization in the same tab. A code can only be exchanged once. |
| Missing from the catalog | Check the server version, the raw manifest URL and outbound access to GitHub release assets. |
| Library search is empty | Save the correct user, check library access and confirm Jellyfin recognizes the files as numbered episodes in a series. |
| Skipped credits still leave a gap | Check the last position reported by the client. Lower the threshold or manually tick the episode. A client that reports neither progress nor a watched event cannot trigger sync. |
| Stuck on Queued | Check the live sync switch after linking accounts. Refresh to see the latest service response. |
| Rating controls missing | Restart after upgrading, hard-refresh the server-hosted web client, check the signed-in tracking user and season mapping, and check that a proxy is not serving a cached index. |
| No season prompt | Check missing episodes and split parts under Progress & ratings. Already scored entries can be edited from the season page. |
| Wrong season or count | Pause sync. Verify both IDs and the full count. Record any local scores before removing and recreating the mapping. |
| MAL did not confirm the finish date | Inspect the remote entry. The plugin checks for a returned date and retries when MAL does not acknowledge it. |
| Service rejects the request | Reconnect the affected account, verify IDs, re-enable live sync and retry. |

## Build and test

From a checkout with the .NET 10 SDK installed, run the following commands.

```sh
dotnet build QA -c Release
dotnet run --project QA -c Release --no-build
dotnet package list --project AnimeSyncarr --vulnerable --include-transitive
```

The plugin assembly is `AnimeSyncarr/bin/Release/net10.0/AnimeSyncarr.dll`. Package this DLL at the ZIP root. Jellyfin supplies its own server dependencies. The root [manifest.json](manifest.json) uses Jellyfin's MD5 field for the exact ZIP bytes. Release assets include a separate SHA-256 checksum.

Run `node QA/authorization.mjs` with Node.js 22+ to test dashboard authorization and callback handling offline. Run `node QA/ratings.mjs` for prompt timing, segment fallback, toggles, completion and score selection.

The QA console runs offline against in-memory HTTP fixtures. It checks thresholds, gaps, split numbering, ratings, persistence, credential protection, provider request fields and error handling. The external account flows and live list writes still need validation against real accounts.

For a Windows integration test, use PowerShell 7 with the unpacked Jellyfin 12.4 server, web client and FFmpeg in the specified directory.

```powershell
./QA/Smoke.ps1 -Server 'C:\tools\jellyfin'
```

The test starts a temporary loopback-only server, creates disposable users and three synthetic episodes, checks permissions, imports history, marks an episode watched and simulates playback at 86%. It checks unmapped tick detection, rescan recovery, completion and both rating types. The offline worker test sends a manual watched event through the background service and verifies both outgoing requests with simulated API responses. It stops the process and prints the temporary data path for inspection. The optional `-Discovery` switch also adds a synthetic show with a public TVDB ID, waits for automatic discovery, and checks both service IDs, full episode count, watch import and protection against duplicates. It also checks recovery from a conflicting MAL film ID on a synthetic second season of Made in Abyss. It requires access to GitHub and AniList. The optional `-Catalog` switch installs the published release and compares its DLL to the local release build before restarting the test server. Use it with the exact packaged build.

Use `-Browser` with Edge and Playwright Core available to Node for a headless playback test. Set `SYNCARR_QA_PLAYWRIGHT` to a local Playwright Core directory if needed. Optionally set `SYNCARR_QA_THEME` to a local ElegantFin CSS file to check theming. The browser uses a disposable account on the loopback test server.

For API details see the [AniList mutation reference](https://docs.anilist.co/reference/mutation) and [MyAnimeList API v2](https://myanimelist.net/apiconfig/references/api/v2).
