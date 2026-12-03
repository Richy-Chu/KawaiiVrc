# Working in this repository

KawaiiVrc is a WPF app (`VrcCompanion/`, net8.0-windows10.0.19041.0) with its xunit suite in
`VrcCompanion.Tests/`. From the repository root:

    dotnet build VrcCompanion.Tests/VrcCompanion.Tests.csproj -c Release -v q --nologo
    dotnet test VrcCompanion.Tests/VrcCompanion.Tests.csproj -c Release --no-build --nologo

A full run is 1415 tests and takes about 7 minutes. CI builds with SDK 8, while a
newer SDK may be the local default: to check SDK 8 compatibility, write a `global.json` with
`{"sdk":{"version":"8.0.427","rollForward":"latestPatch"}}`, build, then delete it.

## Where the app stands

`VrcCompanion/VrcCompanion.csproj` holds the only version. The latest shipped release is **1.0.227**,
and every release from 1.0.78 on has been performance work: on a weak machine the
window froze for five to six seconds at a time, and two log readers ran synchronously on the UI
thread. The changes below are load-bearing and several have no test under them, so read this before
touching polling, image decoding, popups, the section cache or a list's panel.

### What 1.0.78 - 1.0.85 changed

- **Freezes are measured, not guessed.** `Services/UiJobTrace` names the periodic job in flight;
  `Services/UiStallMonitor` logs any gap over 250 ms from a background-priority timer and reads the
  UI thread's own processor time (`GetThreadTimes(GetCurrentThread())`). `MainWindow` subscribes
  both in its constructor and disposes the monitor on close. It costs one stopwatch read and one
  thread-time read per 100 ms tick, and allocates only when it reports.
- **1.0.80** stopped calling `EmptyWorkingSet` on the background trim. Emptying the working set made
  the process report a small footprint and then fault every trimmed page back in. The trim now only
  drops the decoded-image cache (`ImageLoader.TrimMemory`), which is the memory that actually grows.
- **1.0.83** moved both log readers off the UI thread: `MainViewModel.PollInstanceHistoryAsync` and
  `InstanceViewModel.PollLogForChangesAsync` do the file work in `Task.Run`, stop overlap with a
  bool (`_instanceHistoryPolling`, `_logPolling`), re-check sign-in after the await, and apply the
  result back on the dispatcher. `VrChatLogPlayerService` and `InstanceHistoryRecorder` grew
  `_gate`/`_gameGate` locks because a pool thread and the dispatcher now read the same snapshot.
- **1.0.84 / 1.0.85** removed every `DropShadowEffect`. WPF rasterizes that blur in software and
  re-rasterizes it whenever the surface moves, so each popup paid for it on every drag and every
  layout pass. The panels keep the 1 px border and dimmed backdrop they already had. Nothing tests
  this, so the check is the grep: `DropShadowEffect` must not appear under `VrcCompanion/`.
- **1.0.84 lite mode** now also caps every picture decode at 256 px (`ImageLoader.LiteDecodeWidth`
  through `ClampDecodeWidth`, 32 px floor), drops the friend safety-net poll from 10 s to 30 s, and
  keeps one cached section view instead of two. It already stopped the aurora animation and the
  image fade (`Controls/AuroraBackdrop`, `AsyncImage`, `CosmeticImage`).
- **1.0.84** replaced the friend list's per-poll change detection. It used to concatenate every
  row's fields into one string every ten seconds to conclude nothing had changed - a six-figure
  allocation per poll on a large account. It is a 64-bit FNV-1a hash now
  (`MainViewModel.FriendsSignature`) and allocates nothing.
- **1.0.84** routed the activity rows through a `VirtualizingStackPanel`.

### What 1.0.86 changed

- **Image cache reduced in lite mode.** `ImageLoader` normal mode stays 24 MB / 48 entries; lite mode drops to 8 MB / 16 entries, animation cache 12 MB → 4 MB / 8 → 2 entries, 32 → 8 frames, 512 → 256 px max dimension. The ceilings are read from `AppPerformance.LiteMode` on each check rather than captured once, so the Settings toggle applies without a restart, and `MemoryCacheLimitBytes` stays the normal 24 MB the test pins.
- **Background trim more aggressive.** `MainWindow._backgroundTrimTimer` runs every 10 s (was 15 s). `ImageLoader.Shared.TrimMemory()` is called the moment the window is minimized, and deliberately not on `Deactivated`: deactivation fires on every click into another window, so clearing the decoded cache there makes the next focus re-decode everything on screen to save at most the ten seconds the trim timer would have waited.
- **Section cache unchanged.** `MaxCachedSectionViews` stays 2 normal / 1 lite. Do not reduce further: `MainWindowLayoutTests` pins focus-mode persistence across section switches, and `AvatarTabSwitchTests` pins the two-section leave/release behavior.
- **API cache ceilings reduced.** `VrcApiClient` bounded caches shrank: worlds 1000→400, profiles 2000→500, mutuals 1000→200, users 2000→500, cosmetics 32→16, group lists 200→60. These are ceilings, not budgets; `BoundedCache` evicts LRU.
- **Polling intervals slowed.** Activity poll 10 s → 30 s (lite 30 s → 60 s), bio poll 10 s → 30 s, instance history 5 s → 15 s, clock 20 s → 60 s. The clock skips updates while minimized; instance history and activity/bio polls already return early when minimized. Realtime websocket remains the primary path; polls are safety nets.
- **Theme brushes no longer leak.** `MainWindow.ApplyKawaiiTheme` tracks created brush keys, removes old brushes from `Resources` before adding replacements, and freezes all brushes. Previously each accent change leaked `SolidColorBrush`/`LinearGradientBrush` objects into the resource dictionary.
- **FriendAvatarStore caches parsed JSON.** `LoadFile()` keeps the deserialized `StoredFile` in memory with a last-write-time check, re-reading from disk only when the file changes. `WriteFile()` updates the cache in sync. Avoids re-parsing the entire friend-avatar JSON on every poll.
- **WebView2 suspends sooner.** `EmbeddedBrowser.SuspendDelayMilliseconds` dropped 7000 ms → 3000 ms. Losing focus only lowers the renderer's memory target, and `OnWindowActivated` restores it. Nothing is disposed on focus loss. `ReleaseForMemory` disposes the WebView, and `_pendingUrl` is already cleared once a page has navigated, so calling it there leaves a blank page on the next focus - 1.0.86 did this for a hidden cached section, and the visible-page version of it was caught before shipping. Section eviction is the only thing that releases a browser.
- **Timers pause when minimized.** Clock timer skips `OnPropertyChanged` while minimized; instance history poll returns early when minimized.

### What 1.0.87 changed

- **Alt-tab no longer costs the page.** `EmbeddedBrowser.OnWindowDeactivated` called `ReleaseForMemory()` for any page that was not visible, which disposes the WebView of a cached section, so returning to that section came back blank. `MainWindow.OnWindowDeactivated` also cleared the decoded-image cache on every focus loss, so the next focus re-decoded every picture on screen. Focus loss now only lowers the WebView's memory target, and `OnWindowActivated` restores it. Disposal stays with section eviction.
- **The chatbox tick stopped enumerating processes on the UI thread.** `ChatboxViewModel.RefreshOutputMode` called `VrModeDetector.IsVrRunning`, which walks the process list for `vrmonitor` and `OVRServer_x64`, inside the UI-thread scan tick. The 1.0.86 log named it: `ui stall 828ms cpu=687ms of 828ms burning cpu across chatbox-tick`. It now probes on the pool (at most every 15 s) and applies the answer on the dispatcher, the same shape as `PollNowPlayingAsync`.

### What 1.0.88 changed

- **A section switch no longer reloads Discord.** `ShouldKeepSectionView` never named `discord`, so the LRU loop - or the lite-mode limit of one cached view - evicted the Discord section, `ReleaseBrowsers` disposed its WebView, and coming back loaded the page from scratch, which drops a voice call. The method's own comment already promised Discord stayed cached; the predicate enforces it now, because a call is not always audible and `IsDocumentPlayingAudio` cannot stand in for it.

### What 1.0.89 changed

- **A backdrop is never decoded above its source, and an animation has a frame budget.** Measured on
the running 1.0.88: 756 MB private memory, of which only ~196 MB was the managed heap (169 MB of it
large object heap), so guessing at caches would have missed it. The custom backdrop was a 280x275,
66-frame GIF and `ImageBackdrop` asked for 1280 px; WPF upscales, so it decoded 1280x1257, and
WpfAnimatedGif holds every frame decoded at once - about 405 MB for a 0.9 MB file. `ImageBackdrop`
now reads the frame count and source size from the header (`ReadImageInfo`, no pixels decoded) and
decodes at most the source width; `AnimatedBackdropWidth` additionally caps the whole animation at
`AnimatedBackdropFrameBudgetBytes` (96 MB), and returns 0 - still frame - when even 320 px wide
cannot fit. The profile backdrop had the same shape and the same saving.

### What 1.0.90 changed

- **Skia decodes WebP straight to the size the UI needs.** The old `TryDecodeSkia` decoded at the
source resolution with `SKBitmap.Decode`, resized, then copied the result into a managed array with
`GetPixelSpan().ToArray()` - a large-object allocation per picture (7.7 MB for 1600x1200), which is
what left freed large-object space behind. `DecodeSkiaScaled` now asks `SKCodec.GetScaledDimensions`
for a supported size, decodes into a native buffer (`Marshal.AllocHGlobal`, freed in `finally`) and
lets `BitmapSource.Create` copy out of it; measured in `ImageDecodeTests`, 1600x1200 at 96 px is
96x72 and 2,048 managed bytes. `DecodeSkiaFullSize` is the old path kept as the fallback when a
codec refuses to scale. `ToBitmapSource` passes `SKBitmap.GetPixels()` and its stride to WPF instead
of copying the frame into a managed array, so animation frames stopped allocating one too.
- **The animation decoder's `SKMemoryStream` is disposed.** `DecodeAnimationSkia` created one per
file inline and never freed it.

### What 1.0.91 changed

- **The animated backdrop plays its own frames.** `ImageBackdrop` no longer uses WpfAnimatedGif: that library keeps a writeable bitmap of every frame on top of the decoded frames (the 1.0.89 heap dump counted 148 of them, about 45 MB, for the 76 frames of the two shipped wallpapers). The control now decodes frames with Skia at the width it draws them, freezes them, and steps them with a `DispatcherTimer` at the file's own frame times and the 75% speed the old playback used. Measured on the shipped 66-frame 280x275 GIF: 66 frames, 20,328,000 bytes, 5,510 ms loop, 32 ms to decode. The `WpfAnimatedGif` package reference is gone; nothing else used it.
- **A backdrop animation is capped at 96 frames** (`MaxAnimatedBackdropFrames`). A dropped frame adds its time to the frame before it, so the loop keeps the file's length instead of speeding up, and only kept frames count against `AnimatedBackdropFrameBudgetBytes` - a long GIF is thinned rather than shrunk to a blur.
- **Measured 1.0.90 before changing anything:** 786-797 MB private on the running copy, of which the managed heap was 460 MB at its peak and 99 MB live after a collection (661,754 objects); the large-object heap stayed committed at 226 MB, which a running process never gives back. The browsers and Discord are separate processes, so they do not explain the app's own number.

### What 1.0.92 changed

- **A JSON store is streamed to its file, not built in memory.** A 45-second allocation trace of the running 1.0.91 put `ActivityStore.WriteJson` first by a wide margin: 55.65 MB in that window (23.62 MB `System.String`, 31.94 MB `System.Byte[]`), because each save serialized the whole store into a JSON string and then copied that string into a byte array. `AtomicFile.WriteJson` serializes through a 64 KB `IBufferWriter` sink into the staging file and renames it as before; measured in `AtomicFileJsonTests`, writing a 2 MB document allocates 66,728 bytes. The other stores were not in the trace's hot path, so they still use `WriteAllText`.
- **The media gallery pager resets its scroll.** It was the only paged section with no `ScrollViewerBehavior.PageToken`, so Next left the gallery wherever the last page was scrolled to. `MediaLibraryViewModel.PageToken` moves whenever the page or a filter is published, and the gallery's `ScrollViewer` binds it.
- **A page reset survives the layout that follows it.** `ScrollViewerBehavior.OnPageTokenChanged` used to call `ScrollToTop` once, before the next page's rows were published; the list then laid out with the row it still had selected or focused and could pull the viewport back down. It now also resets on the dispatcher at `Background`, after that layout pass. `PagingScrollTests` pins the four orders (rows before the token, rows after it, a focused Next button, a plain page viewer).

### What 1.0.93 changed

- **History is read once and appended to.** The 1.0.91 allocation trace put `InstanceHistoryStore.ReadEvents` second: 20.7 MB of strings in 45 seconds. Every new log event cleared the entries cache, and the next refresh re-read and re-parsed all ~27k join/leave rows - six strings and a `created_at` parse each - only to regroup them. `ReadEvents` keeps the parsed `EventRow`s per account and checks `COUNT(*)`/`MAX(id)` against the table; a live append reads only rows above the cached id, so those strings are never rebuilt. Measured in `InstanceHistoryTests`: 1,385,272 B for a one-event refresh against 2,168,848 B for a cold full read of the same 1,200 events.
- **Nothing unsafe is appended.** A delete changes the count and an out-of-order import sorts before the last cached row, so either one falls back to a full read; `AssignPlayerUserId` edits rows in place and clears the parsed rows explicitly, because neither the count nor the highest id can see an UPDATE. `AppendedEventsProduceTheSameHistoryAsAFreshRead` compares the appended result with a fresh store reading the same database.
- **Every pager returns to the top.** `PagedList<T>` - friends, notifications, both group lists, continuity sessions/people/worlds, the context roster, friends here, recent people, the instance roster, friend locations and recent players - had no page token, so Previous/Next only swapped rows and left the list at the offset the reader had scrolled to. `PagedList.Publish` bumps `PageToken` when the visible page changes, and `Controls/ListPager` answers it with `ScrollViewerBehavior.ResetPageScroll`, which resets the list bound to that page's `Items` and every `ScrollViewer` above the pager. A presence refresh that keeps the page does not bump it, so live updates never yank the reader away.
- **The group popup's moderation roster has a token too.** It shared the popup scroll with the member list but never moved the scroll itself; `GroupModerationViewModel.MembersPageToken` now feeds `GroupViewModel.PopupPageToken`, which the popup binds, so both pagers open their next page at the top.

### What 1.0.94 changed

- **A history refresh reuses the grouping.** 1.0.93 stopped re-reading the parsed rows, but every new event still regrouped all of them and rebuilt every entry (players, visits, times), which was most of what was left of the refresh's allocation. Grouping is strictly sequential: a run of consecutive events at one location can only merge with the run before it, and once a newer run exists for that account nothing can join it again. `InstanceHistoryStore` keeps the `GroupState` list and each finished group's built entry in the same row cache, appends only the rows above `GroupedCount` (`GroupRows`/`AppendGroups`), and rebuilds just each account's last, open group, whose `LeftAt` and `LastSeenAt` still move. A cached entry is reused only while its stored `LocationRow` still equals the one just read, so metadata enriched after the first read still takes effect. Measured in `InstanceHistoryTests` with 1,200 events: a one-event refresh allocates 20,192 B, against 2,135,392 B for a cold read and 1,385,272 B for the same refresh in 1.0.93.
- **The reuse is checked, not assumed.** `RefreshingHistoryReusesFinishedGroupsAndRebuildsOnlyTheOpenOne` asserts the finished rows come back as the same objects while the open one is rebuilt; `AppendingAcrossGroupBoundariesProducesTheSameHistoryAsAFreshRead` compares nine appends (a self leave, a world change, two accounts) with a fresh store, players and visits included. Deletes, in-place edits and out-of-order imports still replace the rows and rebuild every group.
- **An invite VRChat has expired says so.** Invites and invite requests are persisted between launches, but VRChat only accepts a reply to recent notifications; an older one answers 404 "Notification not found" even though the row is still listed, and no client can send that reply. `MainViewModel.NotificationHasExpired` recognises exactly that answer: the reply composer closes with an explanation and the stale row is removed, and a plain Decline of the same row removes it quietly instead of showing the raw server text.

### What 1.0.95 changed

- **Location metadata is read once, not on every refresh.** With the grouping cached, `ReadLocations` was the biggest allocation left in a history refresh: it built a dictionary of every visited world (name, thumbnail, creator, owner) on every poll. Measured in `InstanceHistoryTests` with 300 stored locations: 249,768 B per one-event refresh, against 18,824 B now. `ReadLocationsCached` keeps the dictionary per account and validates it with `_locationVersion` (bumped by every write that touches `gamelog_location`) plus a `COUNT(*)`/`MAX(last_updated_at)` check for another store on the same database. The dictionary is shared and never mutated.
- **Clear notifications one by one or all at once.** `ClearNotificationCommand` drops one row; `ClearAllNotificationsCommand` drops the list. Both add the ids to `_clearedNotificationIds` and persist, so a refresh does not re-add what the user cleared. Clearing is local: it does not hide or answer anything on VRChat.

### What 1.0.96 changed

- **Each notification filter can be marked read or cleared on its own.** The header keeps `MarkAllReadCommand`/`ClearAllNotificationsCommand` for the whole list; the filter row adds `MarkFilteredNotificationsReadCommand` and `ClearFilteredNotificationsCommand`, which work from `_notificationsView` - the selected filter tab plus the search box - so they touch exactly the rows on screen. Clearing still adds the ids to `_clearedNotificationIds` and persists; marking read still goes through VRChat one row at a time.
- **The filter row shows its own counts.** `HasVisibleNotifications`/`HasUnreadVisibleNotifications` are raised from `UpdateNotificationFilterState`, and both buttons hide when the filter has nothing (or nothing unread) to act on.

### What 1.0.227 changed

- **A bundle save reads the record again first.** The library list of one's own avatars is a
  short shape: it names the **security** scan of each upload and not the standard bundle, so a
  save that trusted the card downloaded the scan. `AvatarViewModel.SaveCardBundleAsync` now always
  asks for `GetAvatarAsync(id, refresh: true)` (falling back to the card when the record cannot be
  read) and picks from that, so the standard file is what lands. Measured live on `swee_uwu`
  (`avtr_78bbca9f-…`): library `standalonewindows/security`, fresh record
  `security, standard`, saved 101,019,952 B from `/file/file_pc/3`-style standard URL. Its
  `AvatarBundleReader.Inspect` reports "no block of this bundle could be decoded" and no avatar
  id, so the saved bytes are a UnityFS container this reader cannot name (it does not read the
  saved id); that is a reader limitation, not the save choosing the wrong file.
- **Saved bundles and their records go into per-account folders.** `Services/UploadedAvatarStore`
  owns `uploaded avatar\vrca\<account>\<name> (PC) - <account>.vrca` and
  `uploaded avatar\json\<account>\<same name>.json` (indented, `id/kind/name/authorName/`
  `releaseStatus/platform/file`), so a second account's uploads sit in their own folders instead
  of mixing. The account is the signed-in display name, `account` when signed out. The backup
  index (`avatar-backups`) and the cache view folders are untouched.
- **A cache view card says when its record can no longer be read.** `CacheViewerViewModel.EntryForAsync`
  sets `entry.Note` on failure: a 404 says VRChat no longer has that world's or avatar's record,
  any other error says it could not be asked just now, instead of the card showing a blank
  picture with no explanation. Worlds otherwise behave exactly as in 1.0.226.
- **Tests:** `ASaveDownloadsTheStandardBundleNotTheScannedCopy` and
  `ARecordWithOnlyAScanStillSavesItRatherThanNothing` (`AvatarBundleSaveTests`),
  `ASavedBundleKeepsItsRecordInTheJsonFolderUnderTheSameAccount` (`AvatarBundleRestoreTests`),
  `ARecordVrchatNoLongerHasSaysSoOnTheCard` (`CacheViewerTests`).

### What 1.0.226 changed

- **A save takes the standard bundle, not the security scan.** `AvatarViewModel.BundlesOf` and
  `MainViewModel.Desktop.BundlesOf` kept a copy each of the same filter; both are now
  `VrcFileUpload.DownloadableBundles`, which orders by `VrcFileUpload.VariantRank` (moved out of
  `CacheBundleKeys`, which still asks standard-first), so the card save, the backup and the cache
  page all take the same file for a platform. Measured on the reader's cache: none of the 25 own
  avatars checked owns a bundle there (12,550 key checks, 0 matches); the cache holds world
  bundles, whose keys derive offline (7 of 50 visited worlds matched).
- **A card keeps the record's thumbnail when the full picture is missing.** `CacheViewExporter`
  read `avatar.ImageUrl` / `world.ImageUrl` alone, so a record with only its thumbnail was drawn
  as a letter; both now fall back to the thumbnail, worlds taking their own first
  (`AvatarPicture`/`WorldPicture`, and the same in `CacheViewerViewModel.EntryForAsync`).
- **A readable bundle that names no asset cannot be read as an avatar.** `RunAsync` sent every
  non-avatar bundle to `WorldEntryAsync`, which dereferences `info.WorldId!`; a world bundle is a
  scene and carries no prefab path (verified on the reader's `1's Optimized Box` bundle: neither
  `prefab-id-v1_wrld_` nor `prefab-id-v1_avtr_`, only an `m_Main/` container), so it is now
  counted as one of the "others" and skipped instead of stopping the scan.
- **Tests:** `ASaveDownloadsTheStandardBundleNotTheScannedCopy` (`AvatarBundleSaveTests`),
  `AnExportedCardShowsTheRecordThumbnailWhenTheFullPictureIsMissing` and
  `AReadableBundleThatNamesNoAssetIsCountedAndNeverNamedAsAnAvatar` (`CacheViewerTests`).

### What 1.0.225 changed

- **An avatar's standard bundle is asked about before its security variant.** A record can name the
  upload twice - the `standard` bundle the avatar was published as and a `security` copy VRChat
  downloaded to scan - and it does not promise which comes first. `CacheBundleKeys.PackageFileRefs`
  orders the packages by variant (`standard`, then a record with no variant, then `security`, then
  anything else; `OrderBy` is stable, so equal ranks keep the record's order) before taking the first
  `MaxPackages` refs, so the key the page asks for is the one for the bundle a cache file holds. The
  scan stays behind it as the fallback, because the copy in the cache can be the scanned one.
- **Tests:** `AnAvatarRecordAsksAboutItsStandardBundleBeforeTheSecurityVariant` pins the order for a
  record that lists both variants of both platforms, and that a record naming only the scan still
  gets it asked about.

### What 1.0.224 changed

- **The cache decrypt streams, and runs on the pool.** `CacheBundleDecryptor.TryDecryptTo` opens a
  cache bundle as it writes it: the header and the block table are read from the source `FileStream`,
  then each block's envelopes are decrypted one at a time into a pooled 64 KiB buffer and written
  straight to the destination, where 1.0.222 read the whole file, built the whole plaintext region,
  rebuilt the whole bundle and then copied it into a scratch file. A refused key leaves nothing: the
  bundle is written as `<target>.tmp` and only moved into place when it is complete.
  `CacheViewerViewModel.DecryptAsync` runs the decrypt and the naming `Inspect` on the pool, so the
  window keeps taking input while a several-hundred-megabyte bundle opens. Measured on the
  673,539,668 B world (`13DA57922B9A413B\71e00e6b…\__data`, 673,203,700 B out): 7.25 s, worst
  dispatcher call 12 ms over 472 samples, 247 MB peak private memory. Before the change the same
  decrypt ran on the dispatcher and held the file, the plaintext and the rebuilt bundle at once.
- **Tests:** `CacheBundleDecryptorTests` pins a streamed decrypt against the in-memory one on a
  bundle whose block spans three envelopes, and that a refused streamed decrypt leaves no file.

### What 1.0.223 changed

- **The Cache view page scrolls as a whole.** In a window shorter than the title, the "why a scan
  can come back short" note and the skipped and encrypted strips, the last encrypted card's own
  buttons were cut off the bottom of the page with nothing below them to scroll, so **Show in
  Explorer** and **Open with the key** could not be reached at all. `Controls/CacheViewerView.xaml`
  wraps the page in a vertical `ScrollViewer` and its card row sizes to the cards instead of taking
  the leftover height, so every card is reachable however short the window is.

### What 1.0.222 changed

- **A bundle VRChat's client wrote encrypted can be opened from the Cache view page.** The header and
  the block table are plaintext; only the data region is ciphertext, as a run of
  `[12 B nonce][4 B little-endian length][ciphertext][16 B tag]` envelopes, at most 64 KiB of a
  block each, with the 32 B of framing counted in each block's stored size. `CacheBundleDecryptor`
  walks every block's envelopes with AES-256-GCM, strips the framing, clears `0x400`, puts the table
  at the end and rewrites each block's stored size and both sizes in the header. Measured on the
  reader's cache: `13DA57922B9A413B\71e00e6b…\__data` 673,539,668 B → 673,203,700 B, the 335,968 B
  difference being 10,499 envelopes × 32 B; the output reads as an unencrypted UnityFS bundle with
  its 5,417 blocks and its three `BuildPlayer-Original 1` nodes.
- **A world id derives its key; an avatar id cannot.** `WorldKey` is
  `SHA256(utf8(worldId + "-MKEf6M…"))`, checked against two real files for two ids taken from the
  log's `Joining` lines (`wrld_a55a1069…` and `wrld_0f2ec2c6…`). An avatar's key is handed to
  VRChat's client per file version, and 92 avatar ids from the log tested against 89 encrypted
  cache files authenticated none of them; VRC1337/VRChatStudio's README says the same (a VRCA needs
  its `encryptionKey`), as does the 2026 static analysis of the Unity 6 client. **Do not derive a
  key from an avatar id** - that authenticated none of the real files. The id is a lookup, not a
  source: `CacheBundleKeys` asks `analysis/{fileId}/{version}` through the account's own session
  for the `encryptionKey` VRChat's client is handed, then tries it against the file, so the page
  takes an avatar id as well as a pasted key. A refusal (403/404, or 202 while the analysis runs)
  means no key was issued, and the page says so.
- **The block ceiling was too low for a real world.** `MaxBlocks` was 4,096 and that world's table
  holds 5,417, which read as "the block table is not readable". It is 65,536 in the decryptor and in
  `AvatarBundleReader`, which reads the same table after a decrypt.
- **The page names what it opens the way a restore reads it.** `CacheViewerViewModel.DecryptAsync`
  writes the bundle through `AvatarBundleReader.Inspect`, so an avatar is named from its own prefab
  path and folder, and a world - a scene, which carries no prefab path - is named from the id the
  key came from. It then rescans, so the row moves out of the encrypted strip.
- **Tests:** `CacheBundleDecryptorTests` builds bundles the way the client writes them and pins the
  flag clearing, a block spanning three envelopes, two blocks each with their own envelopes, the
  wrong key, an unencrypted bundle, the world derivation and hex/base64 parsing.

### What 1.0.218 changed

- **Leaving the Discord tab gives its memory back.** Discord's section view was pinned for the whole
  session (`ShouldKeepSectionView` answered `discordOpen`), because evicting it disposes the WebView
  and a reload drops a voice call - so the heaviest browser in the app never went away after its
  first visit. It now follows Brave and Creator Resources: `ShowSection` evicts it when the reader
  leaves, and `ShouldKeepSectionView` keeps it only while it is focused or busy.
- **"Busy" includes a voice call, and the audio flag cannot stand in for it.** A quiet channel
  produces no audio, which is exactly why 1.0.88 pinned the page. `DiscordBrowserViewModel.IsInVoiceCall`
  reads the same DOM `VoiceStateScript` the chatbox already uses; it is refreshed every 5 s while the
  page is alive and once when focus mode ends. `EmbeddedBrowser.HasBackgroundActivity` includes it,
  so `ReleaseForMemory` declines to dispose under a call just as it declines under a download.
- **Leaving asks the page before it drops it.** `EvictDiscordOnceItsCallStateIsKnown` reads the voice
  state once and only then removes the view, because the timer's answer can be up to 5 s old and the
  reader may have joined a call a moment before switching tabs. `_discordEvictionPending` keeps the
  cache limit out of that window (`DiscordEvictionIsPending`), since its decision would use the warm
  flag; `RefreshVoiceStateAsync` joins a read already in flight instead of skipping it, so the
  caller always gets an answer.
- **Everything that ends the call clears the flag.** Leaving for the login page, and `DisposeBrowser`
  (which nulls `Automation`), both reset it, so a stale `true` cannot keep a dead page alive.
- **Do not drop the call guard to free the page sooner.** A silent call is the normal case, and the
  visible result is a dropped call a second after leaving the tab.
- **Tests:** `OnlyABrowserSectionIsPinnedInTheSectionCache` covers Discord's three cases and
  `LeavingTheDiscordSectionDropsItsWebView` reads the eviction call out of `MainWindow.xaml.cs`;
  `BrowserMemoryIsReleasedOnlyWhenAudioDownloadsAndCallsAreIdle` pins the release guard, and
  `AVoiceChannelIsRememberedSoThePageIsNotDroppedUnderTheCall`, `SigningOutClearsTheVoiceCallFlag`
  and `ReleasingThePageClearsTheVoiceCallFlag` pin the flag.

### What 1.0.217 changed

- **WorldBalancer cards show their pictures again.** `ImageUrlHelper.ToThumbnailUrl` turned a full
  `https://api.vrchat.cloud/api/1/file/<id>/<version>/file` URL into a site-relative
  `/api/1/image/<id>/<version>/256`. Nothing resolves that path, so every WorldBalancer row - the one
  index that returns `imageUrl` and no `thumbnailImageUrl` - drew its initial instead of the avatar.
  The rewrite keeps the URL's origin now. Measured live: 784 WorldBalancer rows for "egirl", all
  `…/api/1/file/…/file`; every other index already returns a loadable thumbnail URL.
- **A rate limit is not printed as an outage.** The line read only the breaker's window, and
  `SendProviderAsync` clears that window on any later success from the same index (a picture lookup,
  say), so a refused search fell back to `failed`. An index that answers 403/429/503 now records
  `VrcApiClient.RefusedIndexResult` (-2) in the page probe, and `FormatIndexStatus` takes the refused
  set: it prints `rate-limited` for that page even when the window is gone, and the seconds while one
  is running. Anything else (HTML body, timeout, bad JSON) still prints `failed`.
- **The fetch is no longer cut at 8 s.** A user's page showed eight indexes `failed` with two
  answering; the same ten answered in 1.6 s from here. The federated deadline is 12 s (still under
  the client's 15 s timeout), and every index that answered nothing at all - not a refusal - is asked
  **once more, one at a time**, capped at three per search so an outage cannot cause a second
  fan-out. A refusal is never retried.
- **VRCDB's body fits now.** It ignores `n` and answers the whole match set; "egirl" measured 421 KB,
  over the old 400 KB budget, so the read was cut and repaired. `MaxProviderBytes` is 1 MB and the
  buffer comes from `ArrayPool<byte>`, so a federated search no longer allocates ten 1 MB arrays on
  the large-object heap per request. `VrcdbFixtureTests` grows its saved records past the budget in
  memory (the fixture is smaller than the budget now) and keeps proving the cut-and-repair path;
  `ABodyThatFitsIsReadWholeWithoutRepair` pins the new size.
- **Tests:** `FullVrchatFileUrlBecomesAnAbsoluteThumbnailUrl` and
  `AWorldBalancerRowGetsAUsableThumbnail` (`ImageUrlHelperTests`),
  `StatusLine_SaysRateLimitedWhenTheIndexRefusedThisRequest` (`FetchGuardTests`), and
  `AnIndexThatDidNotAnswerIsAskedOnceMoreBeforeItIsCalledFailed` plus the updated
  `AnIndexThatRefusesIsLeftAloneInsteadOfBeingAskedAgain` (`AvatarViewModelBrowseTests`).

### What 1.0.216 changed

- **The rate-limited line counts down and clears itself.** 1.0.215 said `rate-limited`, but the
  number never moved and the words stayed after the window ended until the next search.
  `AvatarViewModel.OnIndexCooldownTick` is a one-second `DispatcherTimer` started whenever
  `_failedIndexes` holds an index whose `ProviderCooldownSecondsRemaining` is not null. It repaints
  `CommunityStatusText` as `AvatarRecovery rate-limited (42s)`. When the last window ends it re-runs
  the query on screen once (`StartSearchAsync(bypassCache: true)`), so the line and the rows refresh
  by themselves. While that refresh runs the indexes read `rate-limited (retrying…)` instead of
  flashing `failed`. The refresh only runs for the query on screen, while the tab is active, and at
  most twice per query (`MaxIndexCooldownAutoRetries`), so a still-refusing index is not chased in a
  loop. When browse owns the tab, its own backoff keeps the index marked "retrying" while that
  countdown runs; with no backoff scheduled, expiry reloads the browse list (`RefreshBrowse`, page 1
  only, so a reader who paged deeper keeps their page). Returning to the tab restarts the ticker, or
  refreshes at once if the window ended while another tab was showing.
- **The breaker reads the same clock as the ticker.** `VrcApiClient.ProviderNow` goes through
  `TestHooks.UtcNow`, so `TheRateLimitedLineCountsDownWithTheWindow` advances time instead of
  waiting a minute.
- **A picture no index lists is not fanned out again.** `ResolveCommunityAvatarByImageAsync` used to
  ask all ten indexes in parallel for every profile picture. It now asks them in ordered waves of
  three (avtr.icu, avtrDB, AviSeek first), stopping at the first hit, with a 1.4 s deadline per
  attempt. A completed miss is remembered for ten minutes (`FileIdMisses`), so refreshing a profile
  list no longer re-runs ten lookups per private avatar. An index that answers `404/405/422/501` to
  `?fileId=` is remembered as not supporting it (`ProviderSupportsFileIdLookup`) and is not asked
  again this session; a hit marks it as supporting it. Both caches are cleared by
  `SetCommunityHandler`, which is the test seam.
- **Provider filter audit (2026-12-01, live).** Every index's compatibility route was asked the same
  query with `platform=quest|pc|a|w`, `perf=good` and `sort=updated`, against identical baselines.
  avtrDB, VRCDB, AviSeek, PAW, NSVR, avtr.zip, WorldBalancer and VRCNDb returned the same rows in
  the same order for every variant: those routes honour only `search`, `n`/`limit`, `authorId` and
  (where listed in 1.0.214) `fileId`. Do not add parameters to them: avtr.zip answered **429** to
  `sort=updated`. The exception is avtr.icu `/search`, which honours
  `platform=standalonewindows`/`android`/`ios` and its `o` bitmask (`o=1048576` Good+, `o=65536`
  Newest; 36 %, 38 %, 11 % and 4 % overlap against an unfiltered baseline). The app sends no new
  provider parameter as a result.
- **A platform filter that works for every index.** `AvatarViewModel.SelectedPlatform`
  (`Any`/`PC`/`Quest`/`iOS`, a ComboBox beside *Public only*) filters rows locally in
  `MatchesPlatform` through `Avatar.PlatformLabels`. An index that reports no bundles is treated as
  unknown and kept, so choosing *PC* narrows AviSeek and avtr.icu (both return `platforms`) and the
  VRChat rows without hiding the seven indexes that return none. The choice is part of
  `SearchCacheKey`, so filtered and unfiltered searches never share a cached page.
- **Tests:** `StatusLine_SaysRetryingWhileTheCooldownRefreshRuns` (`FetchGuardTests`),
  `TheRateLimitedLineCountsDownWithTheWindow` and
  `ThePlatformFilterKeepsRowsThatDoNotReportPlatforms` (`AvatarViewModelBrowseTests`), plus the
  updated `StatusLine_SaysRateLimitedWhenTheIndexIsSkippedForItsCooldown`, which now asserts the
  seconds.

### What 1.0.215 changed

- **The status line tells a rate limit from an outage.** After 1.0.214 an index that answered
  403/429 was skipped by the breaker but still printed as `AvatarRecovery failed`, which reads as a
  broken provider. `VrcApiClient.ProviderCooldownSecondsRemaining(name)` exposes the breaker's
  window, `AvatarViewModel.FormatIndexStatus` takes an optional lookup, and a failed index that is
  cooling renders as `AvatarRecovery rate-limited` instead of `failed`. An index that fails for any
  other reason (HTML body, timeout, bad JSON) still says `failed`.
- **Both the search and the browse line use it.** `CommunityStatusText` passes the lookup, so the
  Avatar Search page and the browse tab agree. Older callers of `FormatIndexStatus(counts, failed,
  page)` keep working: the lookup is optional and absent means `failed`.
- **Tests:** `StatusLine_SaysRateLimitedWhenTheIndexIsSkippedForItsCooldown` (`FetchGuardTests`),
  `ARefusedIndexReportsItsCooldownWindow` and
  `BrowseStatusSaysRateLimitedWhenTheIndexAskedUsToWait` (`AvatarViewModelBrowseTests`). The browse
  test fails on 1.0.214 with `AviSeek failed` in the line.

### What 1.0.214 changed

- **AvatarRecovery was refusing the installation, not the request.** Re-probed all ten indexes on
  2026-12-01 with the exact app headers. Nine answer search, `?authorId=` and `?fileId=` correctly.
  AvatarRecovery answers `403 {"error":"Access from this IP has been temporarily blocked."}`, then
  Cloudflare 1015. That is an address-level ban: its homepage refuses every UA (Chrome, Firefox,
  Googlebot, empty) on both IPv4 and IPv6 while `robots.txt` still serves. It answered the live
  audit on 2026-11-30, so the ban is a rate-limit window, not an outage.
- **The VRCX protocol needs an install identity, and the app never sent one.** VRCX sends
  `Referer: https://vrcx.app` and `VRCX-ID: <per-install uuid>` on every provider request
  (`avatarCoordinator.js`); the indexes use `VRCX-ID` to rate-limit one installation instead of an
  address. `VrcxInstallId` is now created once, stored as `vrcx-id` under `UserDataPaths`, and sent
  by `ApplyProviderHeaders` on search, author, `?fileId=`, avtr.icu, AviSeek and VRCNDb alike.
- **A refusal now stops that index instead of being retried on every profile.** `SendProviderAsync`
  is the only send path; a 403/429/503 starts a per-index cooldown (60 s, doubling, 8 min ceiling,
  `Retry-After` honoured up to 10 min) and `ProviderIsCoolingDown` skips that one index until it
  passes. The picture resolver asks every index for every profile, which is what kept a refused
  index refusing; the other indexes are unaffected. avtr.icu's old single-provider cooldown is now
  the same breaker.
- **A picture resolved once is not fanned out again.** `ResolveCommunityAvatarByImageAsync` returns
  a record already in `AvatarLookupCache` and remembers its own hits, so repeated profiles cost no
  provider requests.
- **Checked and healthy - do not "fix" these.** Under a simultaneous ten-index fan-out: avtrDB 50
  rows, VRCDB 1000 (446 KB, repaired to 879 within `MaxProviderBytes`), AviSeek 80, PAW 80, NSVR 80,
  avtr.zip 50, WorldBalancer 889, VRCNDb 80, avtr.icu 25 - all valid `avtr_` ids, all under 2 s.
  Every `?authorId=` row carries the requested author. `?fileId=` is answered by avtrDB, AviSeek,
  NSVR, WorldBalancer and avtr.icu; PAW answers `422 []` and VRCDB `404`, which is the contract's
  way of opting out. avtr.icu `/resolve` still needs `QUERY` (`POST` is 404).
- **Not ours to fix.** AviSeek takes ~6 s on a rare-term query (still inside the 8 s deadline) and
  WorldBalancer ignores `n`; both are server behaviour.
- **Tests:** `EveryIndexRequestCarriesTheVrcxInstallIdentity`,
  `AnIndexThatRefusesIsLeftAloneInsteadOfBeingAskedAgain` and
  `AResolvedPictureIsNotAskedOfEveryIndexAgain` pin the new contract.

### What 1.0.213 changed

- **The picture resolver was refused by three indexes and nothing showed it.** Every index was
  probed live on 2026-11-30 for search, `?authorId=` and `?fileId=`. Nine answer, but
  `ResolveCommunityAvatarByImageAsync` asked `?fileId=` with the client's default agent, so avtrDB
  answered `403 Please add proper contact information` and AvatarRecovery and WorldBalancer answered
  the Cloudflare 403 page. The method returns null on a refusal and avtr.icu/NSVR answered, so the
  picture still appeared - the fastest index had quietly stopped contributing.
- **One place applies the identity.** `ApplyProviderIdentity(request, name)` is now the only mapping
  (VRCX token for AvatarRecovery, WorldBalancer and VRCNDb; the repository URL for avtrDB) and every
  provider path calls it: search, author, `?fileId=` and VRCNDb. **Do not inline a user agent in a
  provider request** - a missing call is invisible, because a null result reads as "this index has no
  such avatar".
- **Checked and healthy - do not "fix" these.** avtrDB, VRCDB, AviSeek, PAW, NSVR, avtr.zip and
  avtr.icu answer search with valid `avtr_` ids, names and pictures; every provider's `?authorId=`
  rows carry the requested author id; NSVR and avtr.icu answer `?fileId=`; avtr.icu `/resolve` still
  needs the `QUERY` method (`POST` is 404); AviSeek's browse feed reports 593,881 avatars.
- **Provider behaviour that is not ours to fix.** VRCDB ignores `n`/`limit`/`pageSize`/`take` and
  always returns 1000 rows (about 425 KB), so `MaxProviderBytes` truncates and repairs it; AviSeek's
  search rows usually carry an empty `authorId` while its `?authorId=` lookup fills them; avtr.zip
  and avtr.icu answer `429` to a burst (the avtr.icu cooldown covers that one); AviSeek returned one
  transient `502` on an author lookup and answered on retry.
- **Tests: 1394.** `ThePictureResolverAsksEachIndexWithItsOwnIdentity` pins the resolver's identity
  per index and fails on the 1.0.212 code (the avtrDB request carried the contact agent).

### What 1.0.212 changed

- **The three indexes that answered 403 answer again: the challenge was a client check, not an
  outage.** VRCNDb, AvatarRecovery and WorldBalancer sit behind Cloudflare rules that want the VRCX
  client identity. None of them is broken, and none was removed. Measured with live requests on
  2026-11-30, each answers once the request matches that protocol.
- **VRCNDb's signed route is not for us; its VRCX route is.** `/api/search.php` needs `X-VRCN-Ts`,
  `X-VRCN-Nonce` and `X-VRCN-Sig` = HMAC-SHA256 of the method, path and agent with a key compiled
  into VRCNext, so it cannot be reproduced legitimately. `db.vrcnext.com/api/vrcx?search=&n=`
  answers the same records as a bare array with no signing. It has no page counter (`page` and
  `offset` are ignored), so a later page widens `n` and drops the rows the earlier pages already
  returned; `MaxVrcndbRows` caps the window. The old `{results:[...]}` shape is still accepted, so
  a change either way still reads.
- **AvatarRecovery bans an old VRCX, not the app.** `VRCX/2025.10.1` gets a JSON "This User-Agent is
  banned from accessing the API"; a current token gets `200` with rows. WorldBalancer wants only a
  token in the agent (`VRCX-ID` and `Referer` are not needed) but answers a product-only agent with
  the Cloudflare 403 page. Both now receive `VrcxProviderUserAgent`.
- **One constant carries the VRCX identity.** `VrcxProtocolToken` (`VRCX/2025.11.1`) forms
  `KawaiiVrc/<version> (VRCX/2025.11.1)`, so the app still names itself. Bump the token when a
  provider starts refusing it; **do not drop the token** to make a request "cleaner", and do not
  send it to indexes that never needed it (PAW and the rest keep the client's own agent).
- **.NET cannot parse that agent into a product token.** It keeps the value as a raw header (the
  typed `UserAgent` readback hides it and `HttpRequestHeaders.ToString()` omits it), so
  `WireProbeTests` sends a real loopback request and checks the bytes that go out, and
  `TheIndexesWithAnEdgeRuleAreAskedTheWayItAccepts` pins the path, query and identity per provider.
  Do not "simplify" the agent string to satisfy a readback assertion.

### What 1.0.211 changed

- **Avatar Search fills again, because it stopped flooding the index.** The browse feed asked
  avtr.icu's `/latest` and VRCNDb, and neither answers any more: avtr.icu replies `429` and then an
  empty `{}` once it decides a client is too busy, and VRCNDb's signed route refuses everyone who
  is not VRCNext (`403`; 1.0.212 reads its VRCX route instead). Browsing reads AviSeek's
  catalogue now (`/api/avatars/all?sort=recent&limit&offset`, about 592k avatars, verified at 50
  rows a page), and the status line names AviSeek instead of the two failing feeds. **Do not put
  the browse back on avtr.icu alone:** it is alive, and a single request to it works, but it
  throttles on volume.
- **The volume was ours.** `requests.log` held 20-31 `GET search?…&limit=50` calls every 30 s,
  sustained for the length of the run, with the same names repeated (`test` ten times, `???`
  seven). `HydrateAvatarNamesAsync` re-queues the newest rows on every refresh,
  `QueueLoggedAvatarLookup` only deduplicated while a lookup was in flight
  (`_loggedAvatarLookups.Remove` runs in `finally`), and each attempt read VRChat's record for the
  row's saved id and then asked every index by name. A row whose saved id belongs to a different
  avatar and whose name no index lists can never be identified, and it was re-asked on every pass.
- **A row that answered is settled.** `ActivityFeedViewModel` keeps `_settledAvatarRows`, keyed by
  row id, saved avatar id, name and creator, and `QueueLoggedAvatarLookup` returns for a settled
  row. `ResolveLoggedAvatarAsync` settles in `finally` unless the attempt threw - a failed request
  is not an answer and keeps its turn - and a late creator changes the key, so
  `ApplyLoggedAvatarAuthor` still gets its one new attempt. The set is cleared by an account switch
  and by `Reset`. **Do not remove the settle to make a row retry:** retrying is what got the index
  to refuse the whole app.
- **Repeated name lookups are remembered in `VrcApiClient` too.** `SearchAllCommunityAvatarsAsync`
  keeps an answer per name, limit and provider selection for 5 minutes, coalescing identical
  in-flight calls, but only when an index actually answered. The Avatar Search page passes
  `onPartial` and always asks live, so its results are never stale.
- **avtrDB takes the app's user agent again.** Its validator refuses `contact@vrccompanion.app`
  ("Please add proper contact information"; the domain has no MX) and accepts the project URL, so
  `FetchVrcxProviderAsync` sends `RepositoryUserAgent` for avtrDB only.
- **Tests: 1391.** `ARowThatCanNeverBeIdentifiedIsNotReadAgainOnTheNextPass`
  (`ActivityFeedSnapshotTests`) counts resolutions that started and requires one after two
  hydration passes; it fails on the previous code with "Expected: 1, Actual: 2".
  `RepeatedNameLookupsAskTheIndexesOnceAndKeepTheirOwnProbe` and
  `StreamingSearchesAlwaysAskTheIndexes` (`AvatarViewModelBrowseTests`) pin the memory and that the
  streaming path bypasses it.

### What 1.0.210 changed

- **A pinned world's dialog can create an instance again.** The host rows and **Create instance** were
  greyed out for a world opened from Pinned worlds, while the same world from Worlds worked. The
  button's `CanExecute` reads `WorldDialog.IsLoadingOwners` and the shell's `IsBusy`, and nothing
  raised `CreateInstanceCommand` when those settled: a normal world sets the dialog with both false, so
  the button was evaluated enabled; the pinned path loads the world behind `PushBusy` first, so the
  dialog was set while `IsBusy` was true and the group read still in flight, and the last answer -
  "disabled" - stuck for the rest of the visit. `MainViewModel.WorldDialog` now subscribes to its
  dialog's `PropertyChanged` and re-raises `CreateInstanceCommand`/`RefreshWorldDialogCommand` when
  `IsLoadingOwners`, `IsCreating` or `IsLoading` change, and unsubscribes the previous dialog. **Do not
  make a command depend on dialog state without a raise from that state** - WPF only re-asks a button
  when `CanExecuteChanged` fires.
- **Tests: 1388.** `WorldDialogInstanceTargetTests.TheCreateButtonFollowsTheDialogFinishingItsHostList`
  sets the dialog through `SetWorldDialogForTests`, moves `SetLoadingOwnersForTests` and requires the
  command to be refreshed and enabled; it fails on the 1.0.209 code with "refreshed 0 time(s)".

### What 1.0.209 changed

- **The card grid no longer crashes while cleaning up recycled cards.** `crash.log` recorded a
  `NullReferenceException` inside WPF's `ItemContainerGenerator.Remove`, reached from
  `VirtualizingWrapPanel.CleanUpItems` during a layout pass (the app was on the Worlds section, one
  of the four grids this panel backs). `CleanUpItems` used to build a `GeneratorPosition` out of the
  panel's own child index; the generator's realised order is not the child order once a card has
  been recycled or the list was reset, so the position could point at a container it no longer had.
  It now asks the generator where that item's container is, recycles only when the container *is*
  this child, and otherwise just drops the child. `MeasureOverride` also stops touching the
  generator once `ItemsControl.GetItemsOwner` is null (a section switch or close during a queued
  layout), where the generator is already gone. **Do not go back to `new GeneratorPosition(childIndex, 0)`.**
- **Tests: 1387.** `AvatarTabSwitchTests.ChangingTheListWhileScrolledRecyclesTheGridInsteadOfCrashing`
  scrolls the avatar grid, filters it and clears the filter again, and requires cards to remain
  realised. The crash itself could not be reproduced on demand, so this test passes on the old code
  too; the fix is read from the stack and the generator contract, not from a red test.

### What 1.0.208 changed

- **A live session is saved with its world name as soon as VRChat writes it.** 1.0.207 only named
  rows from the importer, which runs at launch, so a session being recorded right now stayed
  "Unknown world" until the next start. `VrChatLogPlayerService` now parses
  `[Behaviour] Entering Room: <name>` beside `Joining`, keeps it in `_worldName` (cleared by a new
  join, a leave, a log switch and `Reset`), and publishes it as `VrChatLogSnapshot.WorldName`.
  `InstanceHistoryRecorder.Observe` compares it with `_activeWorldName` and writes the first change
  with `InstanceHistoryStore.UpsertMetadata` - one metadata write per session, not per tick.
  **Do not depend on the importer for live rows:** the importer only runs at launch.
- **Tests: 1386.** `InstanceTests.TheRoomLineNamesTheLiveSnapshot` pins the reader's name; the new
  `InstanceHistoryTests.ALiveSessionIsNamedAsSoonAsTheRoomLineIsRead` polls once without a name and
  once with it, then reads the stored row back named.

### What 1.0.207 changed

- **The Social page fills in what the log cannot carry.** Every row it builds comes from an
  `InstanceHistoryEntry`, and the log records a user id and a world id - not a picture or a world
  name - so "Who you play with", the sessions list and the session popup drew a letter for everyone
  but the reader. `SocialViewModel.PersonImageLookup` now answers a picture per user;
  `MainViewModel.InitializeDesktopFeatures` wires it to
  `ImageUrlHelper.PersonThumbnailUrl(await _api.GetUserAsync(id))`, the same /users read the Activity
  and Recent Players pages use (friends and non-friends alike), and `HydratePeopleAsync` applies it
  to `People`, `SessionPeople` and to the sessions list. A null answer is real - the row keeps its
  initial. `PersonImage(userId, stored)` puts a resolved picture on rows built later, so a refresh
  does not flick back to letters. **Do not add a second /users call path on this page.**
- **A visited world gets its name and thumbnail from `/worlds/{id}`.** `WorldLookup`
  (`_api.GetWorldAsync`) plus `WorldResolved` (`InstanceHistoryStore.UpdateLocationWorld`) resolve the
  top-worlds rows and the open session's header, then write the name back to every stored location
  for that world id. The write is why the rest of the app sees the name too: `BuildMediaHistory`,
  Recent Players and the Media page all read the same `gamelog_location` rows.
- **The name starts at the log.** `InstanceHistoryLogImporter` now reads
  `[Behaviour] Entering Room: <name>` and attaches it to the session opened by the preceding
  `Joining` line - the only place a run recorded while the app was closed ever had the name.
  `InstanceHistoryStore.Merge` -> `UpsertLocation` fills an empty `world_name`, so sessions already
  stored as "Unknown world" are named on the next launch from the same logs, with no API call.
- **Tests: 1384.** `SocialPageHydrationTests` pins the picture fill (list and popup), the world
  naming (list and popup, plus the store write) and that a VRChat refusal keeps the initial and the
  recorded id; `InstanceHistoryTests` pins the `Entering Room` name and that one resolved world names
  every stored visit to it.

### What 1.0.206 changed

- **A chosen .vrca can be published without a saved backup.** Every restore step needed a saved
  avatar for its name and picture, so a bundle from a Unity project or another computer had nowhere
  to go: `UploadBundleAsAvatarAsync` returns when no entry is selected. The helper's new
  "Publish a .vrca with no backup" card (`ChoosePublishBundleCommand`,
  `ChoosePublishBundlePictureCommand`, `PublishBundleCommand`, `CancelPublishBundleCommand`) asks for
  the file, the name, the picture and PC/Quest itself, then calls the same
  `UploadAvatarBundleAsync`; nothing on that path reads `ReuploadSource`, `CurrentReupload` or a
  backup index. **Keep the card independent of the restore steps:** it is the only path for a file
  that was never backed up here.
- **The name defaults to the avatar's, not the file's.** `MainViewModel.NameFromBundleFile` drops
  the extension, the ` (PC)`/` (Quest)` marker and the author from a saved file name
  ("Neko (PC) - Kawaii.vrca" → "Neko"), and the typed name goes through
  `VrcFileUpload.SanitizeAvatarName` exactly as a restore's does.
- **A same-named publish is opt-in, and the id inside the file is shown first.** A name the account
  already has refuses once unless `PublishBundleAllowDuplicate` is ticked; the file's baked-in
  avatar id is read on the pool through the existing `AvatarBundleReader` identity cache and shown
  with the usual warning that VRChat's check can still refuse a copy.
- **The pair and the failure wording are shared with a restore.** `VrcFileUpload.PairBundlePlatforms`
  turns a chosen file, an optional saved Quest file, the reader's PC/Quest choice and a fallback into
  `(bundle, questBundle, platform)`: a pair saved side by side goes up as one PC-primary avatar, a
  Quest primary never carries a second Quest bundle, and a lone file stays its own platform.
  `UploadBundleAsAvatarAsync` and `PublishBundleAsAvatarAsync` both call it instead of each keeping a
  copy; **do not grow a second companion block.** `VrcFileUpload.UploadFailureText` is the one
  wording for a refused/cancelled upload (401 session, 403 with VRChat's own text, 429 throttle, else
  `Upload failed (code): message`), used by both paths. Both catches are now one filtered catch, so a
  new exception type has to be added in one place, not two.
- **Tests: 1379.** `AvatarBundlePublishTests` covers the suggested name, the platform read from a
  Quest file name, the picture/sign-in gate, the card in `MainWindow.xaml` (it binds the publish
  commands and never touches `CurrentReupload`), either half of a saved pair, a lone bundle, and every
  upload-failure wording.

### What 1.0.205 changed

- **A save-bundle click answers on the card that was clicked.** `SaveCardBundleAsync` now sets
  `Avatar.BundleSaveNote` before its first await and again with the outcome, and both card templates
  show it under the button row. The page-level `BundleSaveStatus` stays, but it is at the top of the
  page and was off-screen for every card the reader clicked. Do not remove the per-card note: the
  refusal for another account's avatar is the normal answer, so "no file appeared" and "nothing
  happened" look identical without it.
- **"Not yours" and "no bundle" are told apart.** VRChat's record for someone else's avatar lists its
  platforms but with an empty `assetUrl`, so `BundlesOf` is empty either way. When the account does
  not own the avatar and no package carries a file URL, the message is that VRChat only gives the
  file to its uploader; a package list that is simply empty still says no bundle was reported.
- **The avatar detail popup saves too** (`SaveDetailBundleCommand`), into **Favorites Bundle** when
  the avatar is a favourite (VRChat or local) and **Avatar Search Bundle** otherwise
  (`DetailBundleTarget`/`DetailBundleFolderText`, shown beside the button and inside the popup).
- **Tests: 1372.** `AvatarBundleSaveTests` covers the card note after a refused download, the note
  when VRChat withholds the file URL, and the popup's folder choice.

### What 1.0.204 changed

- **A favourite or a search result can save its own bundle, without making a backup.** The card's
  new download button calls `AvatarViewModel.SaveCardBundleAsync`, which reads the avatar record
  fresh (`GetAvatarAsync(..., refresh: true)`, because a community-index card carries no packages)
  and writes every PC/Quest bundle with `DownloadAvatarBundleAsync`. Favourites land in
  `%LOCALAPPDATA%\VrcCompanion\Favorites Bundle`, search results in `Avatar Search Bundle`
  (`Services/AvatarBundleExport.cs`), named like the upload backup: `Neko (PC) - Author.vrca`.
  A same-named file made from a different avatar is detected from the id inside it and the new one
  gets the id's tail instead of overwriting it. VRChat serves a bundle only to the account that
  owns the avatar, so a refusal is a clear status line, not a silent failure.
- **A restored PC + Quest avatar now really has both builds.** The final update only ever sent the
  first package's `assetUrl`/`platform`/`unityVersion`, and VRChat's avatar record endpoint does not
  write the `unityPackages` array we also sent, so the restored copy came back PC-only (seen on the
  reader's `55-_uwu`, whose backup only had a PC bundle; a Quest bundle that was saved never arrived).
  `UploadAvatarBundleAsync` now attaches each extra platform the way the SDK does - one more PUT
  with only that bundle's `assetUrl`, `assetVersion`, `platform` and `unityVersion`
  (`VrcFileUpload.CreatePlatformPackagePayload`). A refusal of that one PUT is reported and the
  already-uploaded platform is kept, instead of deleting the whole restored avatar.
- **A chosen `.vrca` brings its other platform along.** The saved pair sits side by side as
  `Name (PC) - Author.vrca` and `Name (Quest) - Author.vrca`; `AvatarBundleExport.CompanionBundlePath`
  finds the sibling next to the chosen file, `ReuploadBundlePlatformText` says both will be sent, and
  `UploadBundleAsAvatarAsync` makes the PC file primary with the Quest one attached. Choosing either
  file restores one avatar on both platforms - the same result as restoring from the backup entry,
  without needing the entry. Do not send them as two separate avatars: that is two PC-only/Quest-only
  copies with the same name.
- **Tests: 1369.** `EachExtraPlatformIsAttachedWithItsOwnBundlePayload`, `AChosenBundleFindsTheOtherPlatformSavedBesideIt`,
  the two export-folder naming cases and the same-name collision case are in `AvatarBundleRestoreTests`.

### What 1.0.203 changed

- **A restored bundle is rebuilt by UBZig, because renaming the avatar inside it is not enough.**
  VRChat answered 200 for a created avatar whose bundle we had id-patched, then showed "The security
  checks on this avatar have failed": the check reads the file's build, not just the id. This was
  confirmed by reading the reference uploader (`D:\stuff for reuploader\VRC Avatar Uploader 1.4.0`,
  a .NET single-file bundle with `ubzig.exe` embedded): its `UbzigService.RunUbzigHotSwapAsync` runs
  `ubzig --shader-handle-protocol <C|P|U> hot-swap <bundle> <avatarId> 2022.3.22f1 3.10.6 <out>
  [name]`, and both its create and update payloads send `unityVersion 2022.3.22f1`,
  `assetVersion 1`, `platform standalonewindows`. `Services/UbzigHotSwap.cs` does the same for the PC
  **and** Quest bundles (the reference is PC-only) and is called from `PrepareBundleAsync` before the
  old id-only `AvatarBundlePatcher` path, which stays as the no-ubzig fallback. **Do not delete the
  rebuild because "the id is already swapped":** an id-patched old-SDK file is exactly what VRChat
  refuses.
- **The create payload claims the rebuilt build.** `UploadAvatarBundleAsync` sends
  `UbzigHotSwap.TargetUnityVersion` when a rebuild will happen, and the Quest package sends it too;
  otherwise `UnityVersionFor` still reads the file's header.
- **The bundle goes to ubzig through an ASCII temp copy** (`in-<guid>.vrca`). Saved bundles are named
  `55-_uwu (PC) - ЯichψTru.vrca` and ubzig's preflight answers `UBZ-1201` for a path it cannot decode;
  the reference copies every bundle for the same reason.
- **Settings → `UbzigPath`; the restore window has a "Bundle rebuild" card** with `ChooseUbzigCommand`
  (copies the picked exe into `%LOCALAPPDATA%\VrcCompanion\tools` so it keeps working) and states in
  red that without it VRChat will refuse the copy. `UbzigHotSwap.ConfiguredPath` is set from settings
  in the `MainViewModel` constructor.
- **Measured** on the reader's `55-_uwu (PC)`: 60,539,507 B → 60,532,096 B rebuilt, id inside verified;
  the old LZ4 re-store produced 92,875,342 B from the same file. A live rebuild test exists as
  `UbzigHotSwapTests.AnOptionalLiveRebuildNamesTheNewAvatar`, gated on `KAWAIIVRC_UBZIG_TEST_EXE` and
  `KAWAIIVRC_UBZIG_TEST_BUNDLE` (it skips without them, since ubzig is not in the repo).
- **Tests: 1364.**

### What 1.0.202 changed

- **A restore reloads the avatar library when it finishes** (`ReloadAvatarLibraryAfterRestoreAsync`),
  once per single restore and once at the end of a bulk run. The restore had always created the
  avatar (`UploadAvatarBundleAsync` only returns after the fill-in PUT), but the avatar tab kept the
  list read before it, so the account looked unchanged and the copy seemed missing. `LoadAsync`
  always re-reads from the API, so this is a real refresh.
- **Deleting a copy clears the "restored on" note.** `ClearRestoredOn` matched only the saved
  entry's id, but the deleted avatar is the *new* id the restore made, so the note never cleared and
  the restore refused for ever. It now matches the entry id, the recorded copy id
  (`RestoredCopyOn`) and the avatar name, and `MarkRestoredOn` records the created id in
  `restoredCopies` per account. **Keep that id when adding restore paths** - it is what makes a
  delete outside the app detectable.
- **A stale note no longer blocks a restore.** `MainViewModel.RestoredCopyIsGone` (internal, tested)
  checks the notes against a *complete* own-avatar list; a copy deleted on VRChat's website or in the
  game is forgotten and restored fresh. A throttled/incomplete list returns null and the note stands,
  so a short read cannot make duplicates.
- **Tests: 1357.** `AvatarRestoreRecordTests` covers the recorded copy id (including the index round
  trip), clearing by copy id and by name, the stale-note check, and that a missing list never counts
  as a delete.

### What 1.0.201 changed

- **Step 1 of the restore window is a row per backup with its own button, not a dropdown.** The
  ComboBox showed every backup, but choosing the other account's one left the first selected, so a
  backup could be listed and still unreachable. `ReuploadSources` is an
  `ObservableCollection<ReuploadBackupOption>` now (account id, name, counts, saved time, `IsSelected`,
  `ActionLabel`), `UseReuploadSourceCommand` sets `ReuploadSource` and `SyncReuploadSourceSelection`
  marks exactly the row on screen. Two folders describing one account are listed once (newest
  `SavedAt`). **Do not put the backup choice back behind a dropdown or a hidden command** - it is the
  same failure step 2 had in 1.0.198.
- **Tests: 1350.** `ReuploadBackupListTests` reads the step-1 block out of `MainWindow.xaml` and
  refuses a `ComboBox` or a `SelectedItem` binding there, and pins the row's label, counts and date.

### What 1.0.200 changed

- **A created avatar record must carry its platform and Unity build.** 1.0.199 sent `POST avatars` with
  only name, `imageUrl` and `releaseStatus`. VRChat fills a record with no `unityVersion` with its own old
  default, and every later upload of a bundle built for a current SDK came back
  `418 Unity version 2018.1.1a1 too old`. `CreateAvatarRecordAsync` now sends `platform`, `unityVersion`
  (resolved with `UnityVersionFor` from the bundle, then the recorded version, then the SDK default),
  `assetVersion` and an empty `tags`. **Do not trim that payload back to name/image/releaseStatus:** the
  server default is not the current SDK.
- **Tests: 1346.** `AvatarBundleRestoreFlowTests` adds the create body carrying
  `"unityVersion":"2019.4.31f1"` and `"platform":"standalonewindows"` for the fixture bundle.

### What 1.0.199 changed

- **A restore rewrites the id the bundle was built for, before it uploads it.** VRChat compared the id
  baked into the `.vrca` with the record it was uploaded to, and 1.0.196 could only warn. The order was
  read out of the other uploader's own strings (its managed assemblies are stored uncompressed inside
  `VrcAvatarUploader.exe`): it creates the record, runs `ubzig hot-swap <bundle> <new-id> …`, uploads,
  then updates the record - never the other way round. `Services/AvatarBundlePatcher.cs` does the same
  without UBZig: it decodes the block that carries the id, replaces every `avtr_…` in it with the new
  id and writes that block back as LZ4, so no LZMA encoder is needed; untouched blocks are copied byte
  for byte and the header's total size, block table and its compression follow. **Do not put the upload
  back in front of the create:** a bundle that still names the old avatar is exactly what VRChat refuses.
- **The restore order is picture -> create -> rewrite -> upload -> fill in.** `POST avatars` requires an
  `imageUrl`, so the picture is uploaded first; `UploadAvatarBundleAsync` creates the record, uploads the
  patched bundle(s), then PUTs the record with `assetUrl`/`imageUrl`/`platform`/`unityVersion` (plus
  `unityPackages` for a PC + Quest avatar). A failure or cancel after the create deletes the half-made
  record again - a record with no bundle can never be worn.
- **An oversize rewrite says what grew and what the limit is.** Re-storing an LZMA block as LZ4 makes a
  bundle bigger (measured on `55-_uwu`: 60.5 MB -> 92.9 MB). `VrcFileUpload.RewrittenBundleTooLargeMessage`
  names the original size, the rewritten size and the 200 MB cap, and `PrepareBundleAsync` throws it
  instead of letting the upload answer with a bare size error. A bundle already around 130 MB compressed
  can cross the cap and needs a real LZMA encoder to go further.
- **The reader no longer refuses a block bigger than its scan limit.** `Lz4Block` grew a compressor and
  `Decompress` takes `allowTruncated`, so a scan cuts at `ScanLimitBytes` instead of returning null -
  every rewritten block of a large avatar is bigger than that limit. `AvatarBundlePatcher.DecodeAllBlocks`
  is what the rewrite tests compare against.
- **Tests: 1345.** `AvatarBundlePatchTests` (LZMA and LZ4 rewrites decode to identical bytes apart from the
  id, a second rewrite for another account, the compressor round trip) and `AvatarBundleRestoreFlowTests`
  (the request order end to end, the uploaded bytes decoding to the new id, the delete after a failed
  fill-in, the oversize message).

### What 1.0.198 changed

- **Deleting a restored avatar forgets the restore.** `AvatarBackupService.ClearRestoredOn` removes the
  account from `ReuploadedOn` (and clears the legacy `Reuploaded` flag when the account is the
  backup's own), and `AvatarViewModel.DeleteSelectedAvatarAsync` runs it across
  `AvatarBackupService.ListBackups()` after VRChat accepts the delete. Without it the duplicate guard
  kept refusing a fresh restore of the same avatar. The entry itself is never removed.
- **Step 2 of the restore window is a list of accounts with a button each, not a dropdown.** A ComboBox
  needed a selection and a close to line up, and a click that missed either did nothing; the handler
  behind it also depended on the dropdown's event. `UseReuploadAccountCommand` takes the row, sets
  `ReuploadTarget`, and runs `SwitchToAccountAsync` — a click cannot be lost in selection state.
  **Do not put the account choice back behind a dropdown or a hidden command.**
- **Tests: 1331.** `AvatarBundleRestoreTests` adds clearing a restore on another account, clearing the
  legacy flag on the backup's own account, and a no-op when nothing was recorded.

### What 1.0.197 changed

- **The restore window's account picker switches the session itself.** It used to run
  `MultiAccountViewModel.SwitchAccountCommand`, whose busy flag and error only appeared on the
  Accounts page, so a pick in the popup looked like nothing happened. `MultiAccountViewModel` now
  has one public `SwitchToAccountAsync(id)` returning whether it switched (the command wraps it too,
  so both pages take the same path), and `MainViewModel.SwitchReuploadAccountCommand` awaits it and
  shows `ReuploadSwitchStatus` in step 2. The `DropDownClosed` handler and the button both call it.
  **Do not delegate a visible action to another page's command without surfacing its state.**
- **A restore refuses to make a second avatar with a name the account already has.**
  `UploadBundleAsAvatarAsync` checks `UploadedAvatarSnapshot.WasRestoredOn(accountId, backupAccountId)`
  first (the backup's own record, which works without the library) and then the loaded/cached own
  list by name; `ReuploadAllowDuplicate` ("Add another copy") is the documented opt-out. Two
  "55-_uwu" copies on one account is what pressing Restore twice used to do.
- **An uploaded avatar can be renamed, re-pictured or deleted from its card.** The detail panel's
  "Edit this avatar" card is shown only for `SelectedAvatar.IsOwnedByCurrentUser` and offers
  `RenameSelectedAvatarCommand` (through `UpdateAvatarAsync`, same name rules as an upload),
  `UploadSelectedAvatarPictureCommand` (`UploadAvatarImageAsync`, then the record is re-read), and
  `DeleteSelectedAvatarCommand`, which arms on the first press and deletes on the second.
  `VrcApiClient.DeleteAvatarAsync` sends `DELETE avatars/{id}`, treats a 404 as done, and clears the
  avatar caches. A delete from the library saves `AvatarLibraryCache` only when `LibraryComplete`, so
  a partial list never replaces the disk copy.
- **Tests: 1328.** `AvatarEditTests` pins the delete request and its path, a 404 counted as deleted,
  no request for an empty id, and a rename sending the cleaned name.

### What 1.0.196 changed

- **A restore reads the avatar id out of the .vrca and warns before it uploads.** VRChat bakes the
  avatar id into a bundle, so a file copied from an avatar still names that avatar, and a restore
  creates a **new** avatar with a new id. VRChat's client refuses a bundle that names a different
  avatar - "Security checks failed", fallback model - which is what the reader saw. Verified on the
  reader's own backups: `8ki_uwu` carries `avtr_691cd191-…`, `55-_uwu` carries
  `avtr_b3058c6a-…` (index) and the copy restored as `avtr_1d01b6f1-…` failed that way.
  `Services/AvatarBundleReader.cs` reads the UnityFS block table and the first blocks, decoding LZ4
  and raw LZMA1; `Services/LzmaDecoder.cs` is the reference decoder ported to C#. The reader decodes
  at most `ScanLimitBytes` (64 MB) of a bundle, on the pool, cached per path+size+mtime at about
  1.2 s per large avatar. Step 4 shows the id, or a red warning naming both ids. **It warns, it does
  not block**, and **the app cannot patch a bundle**: the other uploader rebuilds it for the new id
  and SDK with `ubzig hot-swap <bundle> <new-id> <unity-revision> <vrcsdk-version>`. Do not tell a
  reader an unpatched restored copy will load.
- **A hand-picked .vrca is declared PC or Quest.** The platform came only from the file name (a backup
  writes "(PC)"/"(Quest)"), so a file from anywhere else was guessed. Step "More options -> The
  bundle file" has a PC / Quest choice (`ReuploadBundleIsPc`/`ReuploadBundleIsQuest`), defaulted from
  the saved slot and then the file name, and `UploadBundleAsAvatarAsync` sends that value as
  `primaryPlatform`. **Do not read the platform back from the name only.**
- **Choosing an account in the restore window signs it in there.** The "Into" picker only selected a
  row; the stored session was switched from the Accounts page, and a failure appeared only there, so
  a pick looked like nothing happened. `DropDownClosed` calls `ReuploadDestinationPicked`, which runs
  `MultiAccountViewModel.SwitchAccountCommand`, and step 2 shows `IsBusy` and `MultiAccountViewModel`'s
  `ErrorMessage` inline (`HasError`). A switched session keeps the chosen backup and moves the pick to
  the account that is signed in now; the destination list also drops a second row with the same name.
- **A cross-account bulk restore says what it is about to do.** `ReuploadRestorePlanText` adds that the
  bundles were built for the original avatars, so VRChat's check can still refuse the copies.
- **Tests: 1324.** `AvatarBundleReaderTests` reads a raw-LZMA and an LZ4 fixture bundle, refuses a
  non-bundle without guessing, and requires a whole GUID after `avtr_`.

### What 1.0.195 changed

- **A restore sends the bundle's own Unity build, not a default.** `VrcFileUpload.TryReadBundleUnityVersion`
  reads the UnityFS header (`UnityFS\0`, big-endian format number, NUL-terminated editor version) and
  `UnityVersionFor` prefers it, then the version VRChat recorded, and only then
  `DefaultUnityVersion`. `UploadBundleFileAsync` resolves it per bundle, so a PC and a Quest build each
  send their own. A hard-coded `2022.3.22f1` described every avatar as the same build - **do not put a
  default back in front of the header.**
- **The single restore sent no platform at all.** `UploadBundleAsAvatarAsync` left `primaryPlatform` at
  its default, so a Quest-only avatar's bundle was uploaded as `standalonewindows`, and a PC+Quest
  avatar's Quest file could become the primary. `PlatformForBundleFile` reads the platform from the
  file name (a backup writes "(PC)" and "(Quest)"; VRChat's own names carry `android`/
  `standalonewindows`) with the item's slot as fallback, that value is passed, and a Quest primary no
  longer also attaches itself as the android companion.
- **No scan wait and no verdict claims.** `waitForScan`, `ReadAvatarScanStatusAsync`,
  `VrcFileUpload.ScanStatus` and `ScanVerdictNote` are gone. 1.0.194's "a copied bundle can never
  work" was never proven; a 200 is reported as a created avatar id and nothing more. **Do not explain a
  fallback model away with a guess about the file.**
- **The "Into" picker keeps the account that was chosen.** `RefreshReuploadAccounts` re-selected the
  signed-in account on every refresh, so a pick made while the helper was open snapped back and the
  restore ran on the wrong account. It keeps the pick while that account is listed (a manual pick of a
  signed-out account is how "Sign in to this account" is reached) and follows a real session change via
  `_reuploadSessionForTarget`.
- **A bulk restore is resumable and does not duplicate.** `UploadedAvatarSnapshot.ReuploadedOn` records
  which accounts an avatar was created on; `MarkRestoredOn` writes it (the run writes the index once).
  A run skips entries already on the target account, and a backup from before this (only the
  `Reuploaded` bool) counts as restored on **its own** account, so another account still receives it.
  Entries are never removed. The run waits 2.5 s between avatars and stops on 429 with the rest still
  pending - 500 avatars in one burst is what throttled the account.
- **The checklist keeps its place.** `RefreshReuploadItems` orders by name (it used to push restored
  entries to the end) and re-selects the row that was on screen, so a restore no longer looks like the
  avatar disappeared.
- **Tests: 1319.**

### What 1.0.194 changed

- **Superseded by 1.0.195:** the ten-second scan wait, the scan wording and the "copied bundle cannot
  work" claim below were removed. The scan is still VRChat's own server-side check.
- **An upload reports VRChat's security-scan verdict, because a 200 does not mean the avatar loads.**
  VRChat scans an avatar's bundles on its servers, and the client refuses to load one whose scan
  failed (fallback model, "Security Checks Failed"). 1.0.193 could create such an avatar and report
  the restore as a success. `VrcFileUpload.ScanStatus` reads `unityPackages[].scanStatus`,
  `ReadAvatarScanStatusAsync` fetches the new record, and a single restore waits about ten seconds
  for a verdict and prints it: `failed` says the scan rejected the 3D file (a bundle built for a
  different avatar is the usual cause), `queued` says it has not finished, `complete` says it passed.
  The bulk restore does **not** wait - ten seconds per avatar would add an hour to five hundred.
  **Do not report a created avatar as a working one:** VRChat's scan, not the POST, decides.
- **Tests: 1313.** `VrcUploadFailureTests` adds the documented scan verdict, an unfinished scan, and
  a record that reports none.

### What 1.0.193 changed

- **Storage uploads send a user agent, so VRChat's edge stops refusing them.** `UploadHttp` was
  `new HttpClient()`, which sends no `User-Agent` at all, and VRChat answers 403 "please identify
  yourself with a properly formatted user-agent containing application name, version and contact
  information" - so every bundle part and every picture PUT was refused there, and 1.0.192's honest
  message is what finally showed the reason. `VrcApiClient.ProductUserAgent`
  (`KawaiiVrc/<version> (contact@vrccompanion.app)`) is what `_http`, the upload client and the
  community index client all send; `CreateUploadHttpClient` builds the upload one with it, and the
  community client reuses the same string instead of repeating the version formula. **Do not create a
  bare `HttpClient` for a VRChat host:** its 403 wording reads like an account problem.
- **Tests: 1310.** `VrcUploadFailureTests` pins the agent's shape (name, three-part version, contact)
  and that the upload client sends it.

### What 1.0.192 changed

- **A refused upload shows VRChat's own reason instead of a guess.** The restore window turned every
  403 on that path into "this account may not be old enough to upload avatars", which hid the real
  answer for an account that had uploaded for years: the same status is also how storage refuses a
  single part (403 `SignatureDoesNotMatch`), how the picture upload and `POST avatars` refuse. Both
  status lines print `ex.Message` now, `PutToUploadUrlAsync` builds its exception with
  `CreateApiException`, and `ExtractApiMessage` reads S3's XML (`<Code>`/`<Message>`) as well as JSON.
  A 5xx with a body is no longer flattened into "server trouble". **Do not put an account-age or
  trust-rank guess back in:** on its own a 403 says nothing about why.
- **Tests: 1308.** `VrcUploadFailureTests` covers a storage signature refusal, a refused upload body,
  an avatar refusal carrying VRChat's message, and a bare 403 that must not invent a cause.

### What 1.0.191 changed

- **Every upload body declares its length, so S3 stops answering 501.** A bundle is sent through
  `VrcFileUpload.Slice`, which is not seekable, so `StreamContent` could report no size and HttpClient
  fell back to `Transfer-Encoding: chunked`; the presigned URL answers `501 NotImplemented` ("a header
  you provided implies functionality that is not implemented", `Header: Transfer-Encoding`).
  `VrcFileUpload.CreateUploadContent(stream, length, md5?, type?)` sets `Content-Length` (plus the
  checksum and type a whole-file upload sends), and both the simple and the multipart branch use it.
  `EveryUploadBodyGoesThroughTheContentThatDeclaresItsLength` reads `VrcApiClient.cs` and refuses a
  bare `new StreamContent(` anywhere in it. **Do not build an upload body by hand:** a chunked PUT
  reads like a server fault and cannot be caught without a live upload.
- **Tests: 1304.** `AvatarBundleRestoreTests` adds the declared length, the checksum and type a
  whole-file upload keeps, and the source guard above.

### What 1.0.190 changed

- **The upload targets the file's latest version, not version 0.** VRChat's create-version answer is
  the whole file, whose **version 0 is the record's own creation entry**, and only the highest version
  accepts an upload. 1.0.189 unwrapped `versions[0]` - that is version 0 - so every restore answered
  `400 Cannot start an upload against anything but the latest version of this file: 0, 1`.
  `VrcFileUpload.LatestVersion` picks the highest version whatever order the answer lists, reads
  `file.category`/`signature.category` from that entry, treats a bare version object as itself, and
  never returns below 1; `CreateFileVersionAsync` uses it, so the file, the signature and the finished
  URL agree. **Do not go back to index 0:** it is not the version that was created.
- **The restore popup drags from anywhere.** `MainWindow`'s `OnReuploadDragStart/Move/End` are preview
  events on the popup's card, and `IsInteractiveControl` walks the visual tree so a press on
  `ButtonBase`, `TextBoxBase`, `ComboBox`, `ScrollBar`, `Thumb` or `PasswordBox` stays with that
  control - buttons click, the name box edits and the list scrolls as before. Dragging only from the
  heading meant scrolling back to the top first, which is what moving the popup avoids.
- **Tests: 1301.** `AvatarBundleRestoreTests` adds the documented version-0 + version-1 answer, a bare
  version object, and an out-of-order version list.

### What 1.0.189 changed

- **A bundle VRChat classifies as multipart no longer fails with "include a part number".**
  `POST file/{id}` answers with the whole file, and 1.0.189 read the answer's first version entry to
  get `file.category` - which found no category and assumed `simple`, so a 50 MB bundle was PUT whole
  and VRChat refused it with a 400. The categories are read from the version entry now (see 1.0.190
  for which one), and `UploadFileDataAsync` also catches exactly that refusal (`NeedsMultipart`: 400
  with "multipart" and "part number") and retries the same version as numbered parts. **Leave the
  fallback in:** the response shape is the one part of this flow that cannot be tested without a
  live upload.
- **A saved or typed name is cleaned before it is sent.** `VrcFileUpload.SanitizeAvatarName` drops
  control, zero-width/bidi (Format), unpaired-surrogate, private-use and line/paragraph separators,
  collapses whitespace, trims, caps at `MaxAvatarNameLength` (60) without splitting an emoji, and
  falls back to "Restored avatar" when nothing visible is left. `UploadAvatarBundleAsync` and
  `UpdateAvatarAsync` both use it, so a restore and a rename follow the same rules.
- **A bulk restore says what it will skip before it starts.** `ReuploadRestorePlanText` counts the
  entries that have a bundle and a picture file that exists and names the rest ("Makes 500 new
  avatars and skips 21 with no bundle and 5 with no picture of 526"), using the same tests the run
  itself applies.
- **One restore can take a new name, a new picture, or both.** `ReuploadUseCustomName` /
  `ReuploadCustomName` (with `ReuploadRestoreNameText` showing the cleaned result) and
  `ReuploadUseCustomPicture` / `ReuploadCustomPicturePath` are independent; `RestoreName` and
  `RestoreImagePath` feed `UploadBundleAsAvatarAsync`, and `CanUploadBundle` now requires a picture
  that exists rather than a saved path. They apply to **Restore this avatar** only; **Restore every
  saved avatar** keeps each saved name and picture.
- **A backup feeds the avatar tab's cache.** `BackupUploadedAvatarsAsync` saves the list it read with
  `AvatarLibraryCache.Save`, and `AvatarViewModel.LoadAsync` publishes the session's cached own list
  before asking VRChat and falls back to the disk copy on a 429 - so the tab shows avatars instead of
  "VRChat's rate limit was reached" after a backup. **Do not make the tab's first read
  unconditional again.**
- **Tests: 1298.** `AvatarBundleRestoreTests` adds the name cap with an emoji, invisible-character
  stripping, the empty fallback, and that ordinary punctuation and emoji survive.

### What 1.0.188 changed

- **A restore has two independent choices: where the backup came from, and which account gets it.**
  This is the Kawaii Studio flow (the exe's "① RESTORE FROM (backup)" / "② INTO (VRChat account)"):
  losing an account must not lose its avatars, so any saved backup has to restore onto any account.
  `AvatarBackupService.ListBackups` reads each folder's `index.json` (never a picture or a bundle)
  and returns `SavedAvatarBackup` rows, so an account that can no longer be signed in to still
  appears. `ReuploadSources` is that list and `ReuploadSource` loads its index locally;
  `ReuploadDestinations` is the app's saved sessions with the signed-in one first, and
  `ReuploadTarget` is only the destination. `ReuploadAccountMatches` now means exactly "the chosen
  destination is the signed-in session", never "same account as the backup"; `ShowReuploadSignIn`
  shows the sign-in shortcut only when it would change something. `EnsureReuploadBackupLoaded`
  restores the *selected* source (falling back to the signed-in account), so **Restore all saved
  avatars** pressed straight from the Data page also works cross-account. `BackupFavoritesAsync`
  still writes only the signed-in account's own folder, and `ShowBackupForAccount` selects only a
  row the picker is actually showing. **Do not tie the source back to the session:** that is what
  made the helper show "Nothing is saved for this account yet" for the one account that needed the
  restore.
- **Tests: 1292.** `AvatarBundleRestoreTests` adds a saved backup listed without an account
  session, and one unreadable backup folder not hiding the others.

### What 1.0.187 changed

- **A bundle backup runs with a position, a per-avatar line and a cancel.**
  `BackupUploadedAvatarsAsync` keeps `IsAvatarBackupRunning`, `AvatarBackupProgress`,
  `AvatarBackupProgressText` and `CancelAvatarBackupCommand`; pictures fill the first 35 %,
  each bundle the rest. `VrcApiClient.DownloadAvatarBundleAsync` takes an
  `IProgress<(long Done, long Total)>` and reports every 4 MB, so the line can say how much
  of the file is down. `CancellationToken` reaches the copy loop, so cancel stops the
  download itself rather than between files. Bundles already on disk are skipped, so a
  cancelled run resumes.
- **The second account's backup no longer hangs on "Reading your uploaded avatars…".** The
  old method caught only IO/HTTP errors; a `VrcApiException` (a 429 on an alt account) escaped
  the async command and left the status line untouched for ever. It is caught with a plain
  answer per status now, and the library comes from the signed-in account's own list (the
  avatar tab's, else the API cache, else one read) rather than a `LoadedLibrary` left over
  from another account - `ApplySwitchedAccount` and `ApplyCurrentUser` both call
  `ReloadReuploadBackup`, and `ClearCaches()` drops the API's copy on a switch.
- **Quest bundles are backed up too, and a PC + Quest avatar restores as one avatar.**
  `UploadedAvatarSnapshot` gained `QuestBundleFile`/`QuestBundleBytes`/`QuestUnityVersion`;
  `AvatarBackupService.SetBundle` files a bundle by platform (PC or Quest slot), and
  `ResolveBundlePath` returns the existing path so a second run does not duplicate it.
  `VrcFileUpload.CreateAvatarPayload(name, imageUrl, releaseStatus, packages)` emits a
  `unityPackages` array when there are two builds (the single-build shape is unchanged), and
  `UploadAvatarBundleAsync` uploads the second bundle and one avatar record. `primaryPlatform`
  lets a Quest-only avatar restore as `android`.
- **Bundles are named for a human.** `AvatarBackupService.FileNamePart` strips what Windows
  refuses and `ResolveBundlePath` builds `Name (PC) - Account.vrca`; a name collision gets the
  avatar id's tail instead of overwriting the other file.
- **Favourites are saved in the same backup.** `UploadedAvatarBackup.Favorites` holds id, name
  and picture; `SaveFavoritesAsync` fills it during a full backup and on its own. Restoring uses
  `AddFavoriteIdsAsync`, shared with the JSON restore, so both work on any signed-in account.
- **The uploaded-avatar list is cached on disk.** `Services/AvatarLibraryCache.cs` saves it under
  `%LOCALAPPDATA%\VrcCompanion\avatar-library\<account>.json`; `AvatarViewModel.LoadAsync`
  publishes that copy before the network read, so a throttled library still renders and the
  "rate limited" line only appears when nothing has ever loaded.
- **The helper is a draggable, three-step window.** `ReuploadOffsetX/Y` are bound to the popup's
  offsets and `MainWindow`'s `OnReuploadDragStart/Move/End` move it from the title bar. The
  optional parts sit behind   `ShowReuploadAdvanced`. It no longer fires the whole own-avatar
  request on open (that was another 500-avatar download), and `ReloadReuploadBackup` runs from
  `ApplySwitchedAccount`, so a switch shows that account's own backup.

- **Friends can be put back.** `RestoreFriendsCommand` reads a friend backup and sends a friend
  request (1.2 s apart, stopping on 429) for everyone not already a friend - the closest VRChat
  API comes to restoring a friend list. `CancelFriendsRestoreCommand` cancels the run through
  `_friendsRestore`; the request in flight finishes, and the ones already sent stay sent.
- **A backup reuses the avatar tab's library instead of re-reading it.** `ReadOwnAvatarsAsync`
  returns `AvatarViewModel.LoadedLibrary` when the tab has loaded one (or the API's cached own
  list), so a backup no longer spends fifteen pages of the avatar endpoint and the throttle
  that follows on every run. It only reads when neither exists. `AvatarViewModel.LibraryComplete`
  plus `VrcApiClient.OwnAvatarsAreComplete` mark a read that reached the end: if VRChat throttled
  it, the backup status says the list may be partial rather than pretending it is whole.
  **Do not put the fresh read back**: it was the main source of the rate limiting the reader saw.
- **Tests: 1290.** `AvatarBundleRestoreTests` covers readable names, collision handling, path
  reuse, the Quest slot, the index round trip, the two-package payload, Quest platform spellings,
  the favourites round trip and preserving bundles across a save.

### What 1.0.186 changed

- **A backup now holds the avatar's own bundle, not just its name and picture.** The tools the
  reader pointed at restore avatars by re-uploading a stored `.vrca`; ours can now obtain that
  `.vrca` itself. `AvatarUnityPackage` gained `assetUrl`, `unityVersion` and `assetVersion` (the JSON
  always carried them), `VrcFileUpload.TryParseFileUrl` reads the file id and version out of
  `.../api/1/file/file_…/1/file`, and `VrcApiClient.DownloadAvatarBundleAsync` streams
  `GET file/{id}/{version}` to `{avatarId}-{platform}.vrca` in the account's backup folder through a
  `.partial` rename. **Only the owning account is served**, so a refusal is reported per avatar
  rather than failing the backup.
- **`BackupUploadedAvatarsAsync` saves the PC bundle for every upload.** It skips an entry whose
  bundle is already on disk (the index keeps `bundleFile`/`bundleBytes`/`bundlePlatform`/
  `unityVersion` across saves), counts refusals, and reports both numbers. `SaveBundleForAsync` is
  the per-avatar piece, also used by **Save this avatar's bundle** in the helper.
- **The helper picks the saved bundle by itself.** `SyncReuploadBundle` runs whenever the displayed
  avatar changes, so **Upload as a new avatar** is one click; `UploadedAvatarItem` shows "Bundle
  saved: … MB" or "No bundle saved".
- **Restore all saved avatars.** `RestoreAllBundlesAsync` uploads every entry that has a bundle and
  a picture as a new avatar on the signed-in account, marks each re-uploaded, can be cancelled
  between avatars, and counts failures. Switching accounts and pressing it is the whole cross-account
  restore.
- **Tests: 1278.** `AvatarBundleUploadTests` adds the asset-URL parser (including `file_` prefix and
  version 0 refusals), `IsPcPlatform`, an avatar record's bundle fields, and a backup index round trip
  that keeps bundle details and never writes the absolute path.

### What 1.0.185 changed

- **Run.Text binds two ways and crashed the window.** `SocialViewModel.SessionWhenText`,
  `SessionDurationText` and `SessionIndexText` are get-only, and `Run.Text` defaults to
  `TwoWay`, so loading `MainWindow` threw `XamlParseException` ("cannot work on the
  read-only property 'SessionWhenText'") and the app would not open at all. All three say
  `Mode=OneWay` now, and `BindingSafetyTests.EveryRunTextBindingIsOneWay` reads the XAML
  and refuses any `<Run Text="{Binding …}">` without it. **Leave that test in place:** the
  same slip is invisible to the compiler and fatal at runtime.
- **An avatar's 3D bundle can now be published, from this app, on any signed-in account.**
  The two uploader folders the reader pointed at (VRC Avatar Uploader 1.4.0 and Kawaii
  Studio) both do the same thing: they take a `.vrca`, put it through VRChat's file API and
  create the avatar record. That path is implemented now: `POST file`, `POST file/{id}`
  with the file's MD5 and a **BLAKE2b-256 signature**, the file and signature uploaded as
  `simple` or multipart parts (`PUT file/{id}/{version}/{fileType}/start?partNumber=N` → S3
  → `/finish` with the ETags), `GET file/{id}` for the finished URL, the thumbnail uploaded
  the same way, then `POST avatars` with `assetUrl`, `imageUrl`, `platform:
  standalonewindows`, `unityVersion` and `releaseStatus`. `Services/Blake2b.cs` is RFC 7693
  (tested against the published 256- and 512-bit vectors); `Services/VrcFileUpload.cs` holds
  the pure shapes (mime types, part plan, version/finish/avatar payloads, the ranged slice a
  multipart upload sends). `VrcApiClient.UploadAvatarBundleAsync` runs the flow and waits for
  VRChat to finish processing instead of failing a queued upload.
- **The re-upload helper has the bundle half.** Choose the `.vrca` a Unity project built, and
  **Upload as a new avatar** publishes it on the signed-in account with the saved name and
  picture (private unless "List as public" is ticked), with progress, cancel, and the new
  avatar id offered as a picture-restore target. Restoring onto another account is switching
  accounts and uploading; nothing else is needed.
- **Favourites restore across accounts.** A favourite is only an id on the account, so
  **Restore favourite avatars** reads a `KawaiiVrc-avatars-*.json` backup, compares it with the
  account's current favourites and adds the missing ones, skipping avatars VRChat answers
  404/403 for. Avatars themselves come from VRChat.
- **Tests: 1269.** `AvatarBundleUploadTests` (BLAKE2b vectors, stream/hash agreement at every
  block boundary, part plans, the payload shapes, a slice that cannot read past its part, a
  missing or empty bundle refused before any request) and `BindingSafetyTests`.

### What 1.0.184 changed


- **Panic can no longer take the app down, and it keeps the sidebar.** The crash log showed the real
  cause of "panic closes KawaiiVrc": VRChat refuses `offline` for non-admins, `PanicAsync` only caught
  three exception types, and the escaping `VrcApiException` became an unobserved task exception that
  the finalizer rethrew, ending the process. `PanicAsync` now guards every step, tries `offline`, falls
  back to `busy` when VRChat refuses it, and reports which one happened. With **Close VRChat** on, the
  compact window is no longer closed either: only a panic without that option hides the window and
  puts the sidebar away.
- **A session opens its own popup, not the world.** `SocialSummary.SocialSession` now carries every
  participant (`SocialSessionPerson`, with `IsSelf`), and `SocialViewModel` keeps the rows it built so
  a click opens a card over the Social page: world, when, duration, everyone who was there with their
  time (avatar, name, "(you)", Profile button), and **Previous session / Next session** plus **Open
  this world**. Escape closes it (`SocialSessionOverlay`, wired into the audit and to
  `CloseSessionCommand`). The old row click opened the world directly, which is why a session showed
  a world and a count but no names.
- **The Social range is a row of buttons, not a clipped text box.** At a narrow window the `Days`
  text box lost its digits and pushed the card's right edge off screen; `SocialRangeOptions` (7 days,
  30, 90, 1 year, all time) binds to `SelectSocialRangeCommand`, and Refresh moved to its own column.
  Per-day totals are 13.5 px bold over 34 px bars.
- **Worlds keeps the world list visible.** The pinned rail is a single row of 258 px cards with the
  actions inline (no second button row), the pin field is 28 px, and Quick join dropped its
  description line into the card's tooltip. Pinning a world no longer pushes the popular grid below
  the fold in a windowed app.
- **Refused reads stop being retried.** `VrcApiClient` remembers avatars that answered 404/403 and
  holds a 90 s cooldown after a 429 on avatar details; avtr.icu gets a 60 s cooldown after a 429/503,
  so a burst of searches/pages stops asking a host that is already refusing. Both cut the failure
  counts in Settings → Advanced → Requests at the source instead of hiding them.
- **A search only fails when nothing answered.** `AvatarViewModel` awaits VRChat's side and the
  indexes separately, so one refused provider no longer cancels the other; a message appears only
  when the result is empty, and it says whether VRChat was throttling or the indexes were down.
- **The re-upload helper now actually restores a picture.** `VrcApiClient.UploadAvatarImageAsync`
  posts the saved PNG to `file/image` (tag `avatarimage`) and points the avatar record at the returned
  URL; `UpdateAvatarAsync` puts the name back. The popup lists the signed-in account's own avatars
  (`LoadReuploadTargetsCommand`), preselects the matching id, and has **Upload picture to this avatar**
  (optional rename). The 3D bundle still needs Unity once for a brand-new avatar id; the popup says so.
- **Updates download over several connections.** `ParallelFileDownloader` implements Velopack's
  `IFileDownloader`: probes for range support and splits an asset over 4 MiB into four ranged
  requests, joining them with a length check; anything unsupported (no ranges, unknown length, a short
  part) falls back to the single stream the updater used before, so Velopack's own checksum still
  sees a correct package. `GithubSource` is constructed with it.

- **Tests: 1240 at the time.** `PanicTests` (a refused offline status falls back to busy and never escapes),
  `ASessionNamesEveryoneWhoWasInTheInstance` (participants, with the reader marked), and
  `ParallelDownloadTests` (a ranged asset is joined byte for byte; a server without ranges still gets
  one correct file).

### What 1.0.183 changed

- **The sidebar is a window you can actually place.** Its header grid had no background, so only the
  letters and buttons were hit-testable: the empty part of the bar never started `DragMove`. It is
  now `Background="Transparent"` across the strip, carries a drag hint, has a real resize `Thumb`
  (a chrome-less window never draws the system grip) and remembers its bounds in settings
  (`CompactWindowLeft/Top/Width/Height`). `SetMainWindowVisible` no longer closes it: opening a
  profile from a row raised the main window, which used to take the sidebar away at the same moment.
  Lock and panic still close it deliberately.
- **Panic closes VRChat, not KawaiiVrc.** `PanicAsync` now records whether `Close VRChat` was asked
  for and whether `LaunchService.CloseGameAsync` succeeded. With it on, the window stays up and says
  what happened ("VRChat is closed" or "VRChat did not close - it is still running"); only a panic
  without that option hides the window. Before, the app always hid itself, which read as panic
  closing the app while the game kept running.
- **The pinned rail is a rail, not a wall.** The card is a compact horizontal strip of 238 px cards
  with a real placeholder in a one-line pin box, spaced Refresh, and an empty state that still offers
  Unpin when a read failed (`PinnedWorldsViewModel.HasPinned`). Previously `ShowRail` was false when a
  failed read left no rows, so the only Unpin button disappeared with it.
- **Social says which row is you, and a session count opens.** `SocialSummary.Build` takes the signed-in
  user id and marks that `SocialPerson` as `IsSelf`; the row shows `(you)` and a YOU chip. Every person
  row has a **Sessions** button: `SocialSummary.SessionsFor` turns each player visit into a row (world,
  local time, length, people there), newest first, and the Social page lists them under the two columns.
  The per-day totals are 12 px semibold over 30 px bars instead of 9.5 px over 22 px.
- **Favourites is paged, opens on slot 1 and returns to the top.** `FavoriteAvatars` is now one page of
  24 (`FavoritePageSize`), with Previous/Next, page text and `FavoritePageToken` bound to the list's
  `ScrollViewerBehavior.PageToken`. `OpenFavoritesSection` selects `avatars1` the first time instead of
  mixing every slot; clicking a slot still toggles it, and the page resets to 0 on a slot change.
  The token is bumped by the paging actions only, so a hydrate/refresh does not yank the reader up.
- **A throttled avatar library keeps what it read.** `VrcApiClient.GetAllAvatarsAsync` returns the pages
  already collected when a later page answers 429 instead of throwing them away, and
  `TryGetCachedOwnAvatars` lets a reload fall back to this session's library. `AvatarViewModel.LoadAsync`
  then shows the avatars with a soft note ("Showing N avatars. VRChat slowed the rest") rather than
  replacing a partly loaded grid with "VRChat's rate limit was reached". A search that gets rows from
  any index no longer turns red because one provider or VRChat's own search failed.
- **A picture that never fades in is no longer a black tile.** `AsyncImage` set `ImageOpacity = 0` and
  relied on the animation to bring it to 1; if the animation did not run the decoded image stayed
  invisible over the dark placeholder. The base value is 1 and the fade animates on top of it. Avatar
  cards also draw `Avatar.Monogram` behind the picture, so a missing record shows its initial.
- **Settings → Advanced → Requests is a table with a failure list.** The endpoint rows are columns
  (reads, failed, average, slowest) with failures and slow requests coloured; below it, **What failed**
  lists the newest failures from `RequestTrace.Failures()` with a plain-language cause (429 throttling,
  401 session, 404 expired invite, 0 timeout). `SessionSummary` counts throttled requests.
- **Data settings backs up the lists, not just the data folder.** *Back up friends* writes a JSON of
  every friend (id, name, trust, status, location, avatar); *Back up avatar lists* writes the uploaded
  and favourite rows; *Back up uploaded avatars* saves each name and PNG under
  `%LOCALAPPDATA%\VrcCompanion\avatar-backups\<account>` with a `reuploaded` flag. The **Re-upload
  helper** popup walks that list one at a time - picture, name, creator, Previous/Next, Copy name,
  Open PNG, Mark re-uploaded - and lets the reader pick which saved account to upload while signed in.
  VRChat exposes no web endpoint that uploads an avatar (that is the Unity SDK), so this is a
  checklist with the files ready, not an automatic upload; the popup says so.
- **Tests: 1236.** `SocialSelfAndSessionTests` (the `(you)` row and per-visit sessions, newest first),
  `FavouritesPagingTests` (slot 1 on open, 24/6 pages, token moves on Next and back), `PinnedRailTests`
  (a failed read keeps the rail and its Unpin), `AFailedRequestIsNamedInTheFailureList` (429 recorded
  and explained).

### What 1.0.182 changed

- **The desktop features act on the app, not beside it.** 1.0.181's sidebar and toasts called
  `OpenFriendProfileCommand`, which is the *open in browser* command - a click left the app for
  vrchat.com. `MainViewModel.OpenProfilePopup(userId, displayName, avatarUrl)` shows the window and
  then opens `OpenUserProfile` (the same `FriendProfileOverlay` the friends list opens, read by id, so
  a non-friend still gets a popup). `OpenFriendProfilePopupCommand` is the command form for XAML
  (`CompactWindow`'s rows); `ActivateAlert` calls it for a clicked toast; the browser command stays on
  the profile menu.
- **Showing the window is its own event.** `ShowMainWindowRequested` (wired to `ShowMainWindow` in
  `MainWindow.Desktop.cs`) replaces the toggle in `OpenMainWindow` and `ActivateAlert`, so opening a
  profile from the sidebar raises the window instead of hiding it when it was already active. The
  toggle stays where it belongs: the tray click and the toggle hotkey. The tray menu gained a Sidebar
  item (`TrayIcon.SidebarRequested`) that runs `ToggleCompactCommand`.
- **Pinned worlds open the world dialog.** `OpenPinnedWorld` called `SearchWorldsAsync`, which made the
  reader pick the world again; it now calls `OpenWorldDetailsForLocationAsync(item.JoinLocation)` (the
  instance pinned) or `OpenContinuityWorldAsync(item.WorldId)`. `PublishWorldsPage` sets `IsPinned`
  from `_settings.PinnedWorldIds`, and every world card has a pin button bound to
  `TogglePinnedWorldCommand`.
- **The Alerts button opens the Alerts tab.** The settings strip binds `SelectedIndex` to
  `MainViewModel.SettingsTabIndex`; `OpenAlertsCommand` selects `MainViewModel.SettingsAlertsTabIndex`
  (5). Do not reorder the tabs in `SettingsTemplate` without updating that constant.
- **Scheduled status rules keep their hours.** `NewRuleStart`/`NewRuleEnd` feed `StatusRule.StartTime`/
  `EndTime` in `AddStatusRule`; before this every scheduled rule ran 22:00-08:00 whatever the reader
  wanted.
- **A locked interface shows no toasts.** `LockNow` closes the toasts on screen and `Announce` skips
  the toast channel while `IsLocked`; the cover would otherwise be decorated with the names it hides.
  Speech, the webhook and the integration API still run behind the cover.
- **Tests: 1230.** `DesktopWiringTests` (in `DesktopFeaturesTests.cs`) pins the three paths that broke:
  `AProfileFromTheSidebarOpensTheInAppPopupAndSurfacesTheWindow` (popup opens by id and
  `ShowMainWindowRequested` fires once), `TheAlertsButtonOpensTheAlertsSettingsTab`,
  `AScheduledRuleKeepsTheHoursTheReaderTyped`.

### What 1.0.181 changed

- **The desktop features are real windows, not extra layers in `MainWindow.xaml`.** The toast overlay
  (`Controls/ToastWindow`), the lock cover (`Controls/LockWindow`) and the narrow sidebar
  (`Controls/CompactWindow`) are separate WPF windows, so the 14,000-line root grid is untouched and
  a bug in one cannot re-lay-out the shell. `MainViewModel` became `partial`: every new member lives in
  `ViewModels/MainViewModel.Desktop.cs`, and the shell only gained small call sites (`InitializeDesktopCommands`,
  `InitializeDesktopFeatures`, `OnSectionShown`, the two announce hooks, `ShutdownDesktopFeatures`).
- **A: tray, close-to-tray, start with Windows.** `Services/TrayIcon` is a hand-rolled `Shell_NotifyIcon`
  on a message-only `HwndSource` (no `UseWindowsForms`, no new package). `StartupRegistration` writes the
  HKCU `Run` value; the Desktop settings tab has the four switches and a start-in-tray option.
- **B: alerts with filters, not a blanket popup.** `NotificationPolicy` decides per event kind
  (friend online/offline/joined your world, invite, invite request, friend request, group invite, other
  notification), honours Do Not Disturb and quiet hours across midnight. `Announce` dedupes the same
  person+kind for 45 s, then feeds `ToastPresenter` (window + `SystemSounds`), `SpeechService`
  (late-bound SAPI, no package) and `DiscordWebhook` (its own `HttpClient` and queue, never behind the
  VRChat request gate).
- **C: global hotkeys and panic.** `GlobalHotkey` wraps `RegisterHotKey` on the main window handle and
  parses gestures written like `Ctrl+Shift+P` (`TryParse`); a combination another app holds is reported
  instead of failing silently. Panic stops the chatbox, sets Offline and/or closes the game - it never
  deletes anything.
- **D: interface lock.** `PinLock` stores only a PBKDF2 hash (`v1$iterations$salt$hash`), `LockWindow`
  covers every screen and swallows Esc/Alt+F4 until the code is right, and the 15 s desktop tick locks
  after `LockAfterMinutes` of `AfkSensor` idle time. The app keeps running behind the cover, so realtime
  and alerts carry on.
- **E: the Social page.** `SocialSummary` turns the local instance history into totals, top people, top
  worlds and the last seven days; `SocialViewModel` builds it with `Task.Run` from the same provider the
  Media page uses, at most once a minute and only while the section is visible (`OnSectionShown`).
  Rows open the person's profile or the world through the existing commands.
- **F: backup, restore, export.** `DataBackupService` zips `settings.json`, the activity feed, friend
  notes/avatars and `instance-history.db`; the database is copied with SQLite's `BackupDatabase`, so a
  running app still produces a consistent file. A restore is staged (`restore-staging` + `restore.pending`)
  and applied in `App.RunStartup` before any store opens a file it replaces; nothing is extracted outside
  the data folder. Sessions export as quoted CSV.
- **G: media favourites.** `MediaLibraryViewModel` keeps a starred set persisted in settings, a star on each
  card (`Themes/MediaTemplates.xaml`), a favourites-only filter, an export of every starred file to one zip,
  and sending the open picture to the Discord webhook.
- **H: pinned worlds.** `PinnedWorldsViewModel` holds the rail on the Worlds page. The shell does the
  reading (`GetWorldInstancesAsync` once per pinned world per refresh) and matches friend presence from
  what is already loaded - the rail never starts a request of its own. A world is pinned by pasting a
  `wrld_…` id or link.
- **I: local integration API.** `IntegrationApi` is a loopback `TcpListener` (no URLACL, no admin) serving
  read-only `/health`, `/state`, `/friends`, `/instance` and `/events` (a ring of 200), with an optional
  token. It only answers from the snapshot the shell hands it, so it cannot cause a request.
- **J: the sidebar window.** `CompactWindow` lists the online friends, opens their profiles and offers
  Lock, Panic and alerts without the full window; always-on-top is a setting.
- **K: status rules.** `StatusAutomation.Decide` runs ordered rules (alone, with-friends, in-world, schedule)
  in the desktop tick while in a world, and `StatusRestorePrevious` puts back the status from before the
  first rule took over.
- **L: avatar limits are explained, not invented.** VRChat's API reports only its performance rank, so
  `AvatarPlatformLimits` explains the worst rank across the platform bundles and names the platforms;
  `Avatar.PerformanceExplanation`/`PerformanceLimitsNote` draw it in the avatar details panel. No polycount
  numbers are made up.
- **Nothing system-wide runs in a test.** `TestHooks.AllowDesktopIntegration` is false in the xunit host and
  outside the app shell, so a test run registers no tray icon, no shortcut, no toast window and no socket;
  the policy logic is unit-tested directly. No new poll is faster than 15 s, the only new work on the UI
  thread is the already-existing tick, and `DropShadowEffect` still appears nowhere.
- **Tests: 1227.** `DesktopFeaturesTests` adds the quiet-hours/DND/channel rules, PIN hash round trip and
  malformed hashes, the four rule conditions plus status normalisation, social totals/ranking/range,
  backup round trip through a real SQLite file, the zip-slip case, CSV quoting, the integration API's
  health/state/token/events/404/405 answers, hotkey parsing, the rank sentences, the pinned rail, and
  media favourites toggle/export.

### What 1.0.180 changed

- **A similar name is not the same name.** 1.0.179 used `ImageUrlHelper.AvatarNamesLikelyMatch` (punctuation-insensitive plus a
  bounded edit distance) for records read by a row's id, which could let "Summer V2" answer for a "Summer V1" row. The new
  `ImageUrlHelper.SameAvatarName` ignores only case, width (`NormalizationForm.FormKC`) and punctuation - plus the IPA click
  letters VRChat names use in place of `!` and `|` - and requires the remaining letters and digits to be identical. Use it
  wherever the avatar is already anchored: `ResolveLoggedAvatarAsync`'s `nameFits`, the popup's id record, a profile naming
  the row's avatar (`ApplyKnownLoggedAvatar`, `ResolveActivityAvatarAsync`, `SetPersonAvatarImage`). `AvatarNamesLikelyMatch`
  stays for this account's own library only, where a near name can only be one of its own uploads.
- **Stored rows heal from the current log.** A row an earlier run saved without a creator stayed locked until that person
  switched again. `MainViewModel.ApplyLoggedAvatarChanges` collects the creator the log knows for each player's current
  avatar and calls `ActivityFeedViewModel.ApplyLoggedAvatarAuthors` once per instance (`_loggedAuthorsHealed`, reset on a
  location or account change, only when the feed `HasLoaded`). It stamps authorless `AvatarChanged` rows whose name matches
  that player's current avatar, saves once, and lets the visible page resolve on its own schedule. It only considers the last
  24 hours: the log knows the player's *current* avatar, so an older row may be a different avatar sharing the name.
- **The instance Avatar filter rebuilds a row when its creator arrives.** `InstanceActivityFeed.KeyFor` now includes the
  event's avatar name and creator, so the late unpack line produces a fresh `InstanceActivityItem` instead of reusing the
  switch's row (which kept the empty creator and could never be looked up). The rebuilt row resolves by name and creator.
- **Tests: 1191.** `SameAvatarNameIgnoresOnlyPunctuationWidthAndCase` (7 spellings, including "Summer V1" vs "Summer V2"
  and "Summer V1" vs "Summer V1 (PC)"), `StoredRowsTakeTheCreatorTheCurrentLogKnowsForThatAvatar` (heals Vesta, refuses
  Summer V1 from a V2 log, refuses a 3-day-old row, and checks the save), `StoredAvatarRowsAreHealedFromTheCurrentLog`
  (the shell wiring through `TestHooks.ApplyLoggedAvatarChanges`), and `AnAvatarCreatorThatArrivesLaterRebuildsTheInstanceRow`.

### What 1.0.179 changed

- **VRChat prints an avatar's creator after the switch, not with it.** The client writes `Switching <player> to
  avatar <name>` when the download starts and `Unpacking Avatar (name by author)` when it finishes. Measured in
  the user's own log, that gap was 5 s for a 68 MB avatar and 8-101 s for others: 51 of 295 paired switches
  were later than the 3 s `TryAttachAuthorToRecentSwitch` allowed, so the row was saved without its creator. A
  row with a name and no creator cannot be searched (1.0.157/1.0.166), so it kept its empty picture and its card
  said VRChat did not report the record. `UnpackAuthorWindow` is 2 minutes now, and the window is only the
  distance to the switch: the row must still be that avatar's, by that player, with no creator.
- **A switch back to an avatar VRChat already has loaded keeps its creator.** It writes no unpack line for it, so
  `_avatarAuthorByAvatar` (player + avatar name) remembers what this player's own earlier load paired. Only a
  switch to a different avatar forgets `_avatarAuthorByPlayer`; an author is never looked up by avatar name alone,
  which is the cross-player borrow 1.0.164 removed.
- **A creator that arrives late is given to the row already saved.** `ApplyLoggedAvatarChanges` wrote a row only
  when the avatar *name* changed, so the later unpack line was dropped. `_lastLoggedAvatarAuthors` notices the
  change and `ActivityFeedViewModel.ApplyLoggedAvatarAuthor` stamps the newest authorless row for that player and
  name, saves it, and starts the name+creator lookup an on-time creator would have started.
- **A profile that names the row's avatar fills a picture-less row.** `ResolveActivityAvatarAsync` only adopted
  `/users/{id}` when the row's existing picture matched the profile's, which a row with no picture never can. It
  now also adopts when the profile names the same avatar (tolerant match), and takes its picture and creator.
- **Names are compared the way VRChat spells them.** The log's `!~Cassidy~!` and the record's `ǃ~Cassidy~ǃ` are
  one name, and the exact comparison refused the row its own record. `ImageUrlHelper.AvatarNamesLikelyMatch` is
  now also used where the avatar is already anchored: a record read by the row's own id
  (`ResolveLoggedAvatarAsync`, the Activity popup), a profile naming the row's avatar
  (`ApplyKnownLoggedAvatar`, `SetPersonAvatarImage`). Never as the only evidence that two avatars are the same.
- **A visible row with a creator gets its lookup back.** `QueueVisibleAvatarLookups` queued only id-bearing or
  pictured rows, so a stored name+creator row never asked. Those rows are queued once per row per session now.
- **Tests: 1181.** `AnUnpackLineThatArrivesAfterASlowDownloadStillNamesTheSwitch`,
  `SwitchingBackToAnAvatarThisPlayerAlreadyLoadedKeepsItsCreator`,
  `ALateCreatorNamesTheRowThatWasSavedWithoutIt`,
  `APunctuationOnlySpellingDifferenceStillNamesTheRowsAvatar`,
  `AProfileThatNamesTheRowsAvatarFillsItsIdAndPicture`.

### What 1.0.178 changed

- **The instance roster finishes filling in the background.** 1.0.177 capped hydration at eight players
  per refresh and left the rest until the next one, so a 27-player instance kept most rows on the
  generic person icon. `InstanceViewModel` now runs `ProfilesPerPass` = 6 and schedules the next batch
  itself with `_profileTimer` (900 ms, `ProfileBatchInterval`), only while the page is active. `NeedsProfile`
  is the filter, and `InstancePlayerItem.ProfileAttempted`/`ProfilePictureAttempted` mean a row is asked
  at most once per roster. `SetActive(true)` resumes a partly filled roster. **Do not remove the attempt
  flags:** without them a row whose record returns nothing is re-read on every tick.
- **A rebuild keeps what a row already knows.** `BuildPlayers` created a fresh `InstancePlayerItem` for
  every log-only player, so each join or leave (the log poll rebuilds the roster) blanked every resolved
  profile and picture and spent the reads again. `knownProfiles` now carries the previous rows and the
  log-only branch and `AddUser` construct from their user, with `CopyPresentationAttemptsFrom` carrying the
  picture attempt. `AJoinKeepsAHydratedLogPlayerWithoutReadingThemAgain` pins it.
- **A 429 no longer holds the request gate.** `requests.log` from the running app showed VRChat answering
  `avatars?...&search=...&marketplace=all` with 429 repeatedly; each search was retried twice (2 s + 4 s)
  while holding `_requestGate`, and other requests were logged with `wait=169498ms`. `SendApiAsync` now
  releases the gate for the backoff and re-acquires it (`gateHeld`), so a throttled endpoint cannot block
  worlds, players or the instance.
- **Avatar search throttling is a cooldown, not a queue.** `SearchAvatarsAsync` sends one attempt
  (`retryOnRateLimit: false`); an exception with 429 sets `_avatarSearchCooldownUntil` (60 s) and rethrows,
  and any search inside the cooldown returns an empty `AvatarSearchResult` without a request. This is what
  keeps a page of name lookups from rebuilding the queue that made every section slow. It can only make
  `SearchAvatarsAsync` answer with fewer rows, never change an accepted record; leave it in place.
- **The request counts are in the app.** Settings → Advanced → **Requests** shows
  `RequestStatsViewModel`'s session totals (`RequestTrace.SessionSummary`), the current window
  (`Snapshot`) and `RequestTrace.Slowest(8)` (ordered by single worst request). The view model only ticks
  while `SelectedSection.Key == "settings"` (`RequestStats.SetActive`). The file log is unchanged.
- **Tests: 1176.** `RequestTraceTests` adds `TheSessionNamesTheEndpointWhoseSingleRequestTookLongest` and
  `AThrottledAvatarSearchIsAskedOnceAndThenParked`; `InstanceTests` adds
  `AJoinKeepsAHydratedLogPlayerWithoutReadingThemAgain`. A test that drives `RefreshRosterFromLogAsync` must
  run under `WpfTestHost.RunAsync`, not `RunOnSta`: that method's `Task.Run` poll resumes on the pool and its
  collection updates need the dispatcher thread.

### What 1.0.177 changed

- **A request log exists: `%LOCALAPPDATA%\VrcCompanion\requests.log`.** `Services/RequestTrace` counts every
  `SendApiAsync`, `SendUrgentApiAsync` and community index read, and writes one line per 30 s window (request
  count, failures, 429s, time queued behind the app's gate, and the six busiest endpoint groups with average
  and max time), plus a line for any single request over a second. Endpoint ids are stripped (`users/usr_123`
  is `users`) so a page of rows reads as one group. Bounded and safe to delete; `RequestTraceTests` pins the
  grouping and the window text.
- **The instance roster no longer queues the whole app behind itself.** `InstanceViewModel` hydrated every
  player one request at a time (a user read, plus the heavy `profile/{id}?withGroupsAndWorlds=true` when the
  user had no picture). A 27-player instance meant tens of requests at ~200 ms spacing on the shared gate,
  which is why worlds, friends and the instance stalled. It now hydrates at most 8 players per roster refresh
  (the rest on the next one) and only asks for a profile after a user record answered. **Do not move
  `users/{id}` reads onto their own gate:** that was tried and it reorders the avatar/profile lookups pinned by
  `FriendAvatarProfileTests` (`UnresolvedProfileImageFallsBackToTheProfilePictureWithoutClaimingPrivate`,
  `OpenProfilePicksUpAvatarSearchResultsAddedLater`).
- **An instance-history entry hydrates within a budget.** `HydrateEntryAsync` used to run a display-name search
  (the most expensive read, on the shared gate) and two reads per player for every player in the entry. It is
  capped at 6 name searches and 16 profile reads per open; the remaining rows fill on the next open.
- **No per-switch request anywhere.** 1.0.176 removed the switch-triggered `/auth/user` read; a sweep for
  request-per-row paths after it found the roster, the history hydration and the avatar popup (which asks at
  most once per click, through the 60 s shared account read). The Activity feed and its paging stay local.

### What 1.0.176 changed

- **1.0.175 asked `/auth/user` once per row and once per switch, and that stalled everything else.** `ApplySelfLoggedAvatar`
  fired a fresh account read on every unresolved switch, and `ActivityFeedViewModel.ResolveLoggedAvatarAsync` (which runs
  for every visible Activity row and again on every page publish) could read it too. Each read competes with the roster
  polls, and VRChat rotates the auth cookie, so worlds, players and the instance stalled and the session could answer 401
  until a restart. Removed: the switch-read entirely, and the feed path is local-only again.
- **One account read, shared and throttled.** `VrcApiClient.RefreshCurrentUserAsync` is single-flight and reuses a read
  for 60 s; `GetCurrentUserAsync` records its own success so any account poll counts. Only the avatar popup asks (once per
  click at most), and it is now the *second* step: stored own-row evidence, then the shared read, then the own library.
  `ResolveAccountAvatarAsync` is the per-row helper and never uses the network (`KnownCurrentAvatarFor` → own library).
- **A self switch is stamped by the ordinary account poll.** `StampSelfSwitchAvatar` now matches the log's spelling against
  the record's with `ImageUrlHelper.AvatarNamesLikelyMatch`, so `pixal-ft_uwu`/`pixel-ft_uwu` still gets its id and picture
  from `ApplyCurrentUser` at the next poll without an extra request.
- **Tests: 1163.** `ASelfSwitchReReadsTheAccountRecordWhenTheLoadedCopyHasNoAvatar` still pins the popup refresh; the rest of
  the own-avatar suite is unchanged and green.

### What 1.0.175 changed

- **The account record is re-read, not assumed.** `MainViewModel.ApplySelfLoggedAvatar` used to write `CurrentUser.CurrentAvatar`
  from `AvatarLookupCache` alone; when the name cache missed (VRChat spells the log's own upload `pixal-ft_uwu` for a record
  called   `pixel-ft_uwu`), it blanked the id, and every later own row - and its card - had nothing to resolve from. It now
  keeps the log's name on the account (1.0.176 removed the per-switch account read it first added there; the ordinary
  account poll stamps the row).
- **A record with no avatar name no longer contradicts the log.** `KnownCurrentAvatarFor` accepts a record whose
  `currentAvatarName` is empty (there is nothing to disagree with), and still refuses one that names a different avatar.
- **A self row carries the id its caller already knows.** `ActivityFeedViewModel.ApplyLoggedAvatarChange` takes optional
  `knownAvatarId`/`knownImageUrl` and stamps them on the row; `ApplySelfLoggedAvatarChange` passes the account's avatar. A
  self row also no longer adopts the account's *previous* avatar from an unnamed payload (`requireNameMatch: entry.IsSelf`) -
  right after a switch that payload is the avatar worn before it.
- **Stored evidence answers last.** `ActivityFeedViewModel.FindOwnAvatarEvidence` returns the newest own switch that already
  has an id and picture for that (or a near-spelled) name; `MainViewModel.OwnAvatarEvidence` turns it into a card, so an
  older row heals from a row the account record already confirmed.
- **Tests: 1163.** `ASelfSwitchReReadsTheAccountRecordWhenTheLoadedCopyHasNoAvatar` (loaded session has no avatar, own
  library 500s, `/auth/user` has it) pins the refresh path.

### What 1.0.174 changed

- **VRChat's log spells an own upload differently from its record.** The log line says `pixal-ft_uwu` while the record
  (and VRChat's own UI) say `pixel-ft_uwu`, and every lookup matched names exactly, so 1.0.173's own-library path
  returned nothing and the card stayed on "Checking" forever. `ImageUrlHelper.AvatarNamesLikelyMatch` normalises
  punctuation/case and allows a bounded edit distance (1 for names of 4-7 characters, 2 above that); `VrcApiClient`
  uses it only inside this account's own library, where a near name cannot hand back somebody else's avatar.
- **A self switch answers from the account record before any request.** `VrcApiClient.KnownCurrentAvatarFor` reads
  `CurrentUser.CurrentAvatar`/`CurrentAvatarName` (already loaded, so no request), and `MainViewModel.ResolveActivityAvatarAsync`
  asks it first for a row about this account; `CompleteOwnAvatarAsync` then applies the id/picture to the row and reads
  the full avatar record (cached) for platforms, dates, tags and release status. `ActivityFeedViewModel.ResolveLoggedAvatarAsync`
  uses the same fast path for the row picture, and `QueueVisibleAvatarLookups` queues a name-only **self** row (other
  players' name-only rows stay unqueued: with no creator a search is the guess 1.0.157 removed).
- **A card cannot stay on "Looking it up…" forever.** `ResolveActivityAvatarInBackgroundAsync` gives the lookup 8 seconds,
  calls `Avatar.SettleRecord()` when it has not answered, and still upgrades the card if the answer arrives later.
- **Tests: 1162 (1.0.174).** `ASelfSwitchResolvesWhenTheLogSpellsTheAvatarDifferently` (own library, one-letter difference) and
  `ASelfSwitchResolvesFromTheAccountRecordWithoutAnySearch` (the library is never requested) pin the new path;
  the picture-source label is now `Your own VRChat avatar record` for both the popup and the row.

### What 1.0.173 changed

- **A switch this account made resolves from the account's own avatar library.** VRChat's log names the avatar but never
  its id, and no public index carries a private upload, so `pixel-ft_uwu` opened "Unavailable" with no creator,
  platforms, dates or picture. New `VrcApiClient.GetOwnAvatarsAsync`/`FindOwnAvatarAsync` cache the `avatars?user=me`
  library (also seeded by `GetAllAvatarsAsync`, cleared in `ClearCaches`) and match the logged name — and the logged
  creator when there is one, never a same-named upload by somebody else. `MainViewModel.ResolveActivityAvatarAsync` and
  `ActivityFeedViewModel.ResolveLoggedAvatarAsync` ask it only for a row whose `UserId` is the signed-in account (or
  `IsSelf`), so no other player's row can borrow this account's avatar. The resolved id/picture are stored on the row and
  the record is what the popup opens.
- **The placeholder card stopped claiming "Unavailable" before VRChat answered.** `Avatar.IsRecordPending` makes the card
  say `Checking VRChat…` (`ReleaseStatusBadge` = CHECKING), hides `ShowViewOnly` and disables `CanUse`; a checking panel
  covers the picture instead of the lock. `CreateActivityAvatarFallback` no longer sets `ReleaseStatus = "unavailable"`,
  and when the lookup returns nothing `Avatar.SettleRecord()` ends the pending state, sets `unavailable`, and replaces the
  endless "Looking it up…" (see `MainViewModel.ResolveActivityAvatarInBackgroundAsync`). Do not remove `SettleRecord`: the
  old code left an unresolved card promising a lookup forever.
- **Labels name the visibility, creator and platforms.** `ReleaseStatusLabel` maps `public`/`private`/`hidden` to
  Public/Private/Unlisted; `VisibilityText` explains who may wear it; `AuthorText` says "Creator not reported" instead of a
  bare `by`; `PerformanceText` reads VRChat's own per-platform rating (`UnityPackages`, impostors excluded); `Monogram`
  stands in for a missing picture. The detail XAML binds these, and the no-picture box draws the initial.
- **A readable private record keeps its picture in the instance box.** `ActivityFeedViewModel.ResolveAvatarPictureByIdAsync`
  no longer refuses a record because it is private; only an unavailable record is refused. VRChat answering the record is
  what makes its picture the row's picture, and another account's private avatar still cannot be fetched at all.
- **The private/unavailable/locked cards keep the creator the log named** (`AuthorName = entry.AvatarAuthor`), so they are
  labelled instead of blank.
- **Tests: 1160.** `ASelfSwitchOpensTheAccountsOwnPrivateAvatarWithItsDetails` and
  `AnotherPlayersSwitchNeverOpensTheAccountsOwnAvatar` pin the own-library rule, `ACheckingCardNeverClaimsToBeUnavailable`
  pins the pending/settled labels, and `AvatarChangedPictureWithoutAnIdOpensAViewOnlyPopup` becomes
  `AvatarChangedPictureWithoutAnIdOpensACheckingPopup`.

### What 1.0.172 changed

- **Every visible Activity page resolves its own avatar rows.** Only the newest 24 rows were re-read on startup, so an
  older switch row (page 5 of 282 in the report) kept its empty slot forever. `PublishPage` now calls
  `QueueVisibleAvatarLookups`: a row with an id is read by that id, and a row with a picture but no id is resolved in
  the public indexes by that picture, so View avatar has an id too. `_avatarRowLookups` remembers each row (per session,
  cleared in `SetAccount`/`Reset`), because `ResolveLoggedAvatarAsync` removes its own id from `_loggedAvatarLookups` in
  `finally` and a realtime event publishes the page often - without that set a refused record would be re-read forever.
- **A row that VRChat's log did not name is no longer a dead button.** `ActivityEntry.CanOpenAvatar` is
  `IsAvatarChange`, so every avatar row opens its card; `AvatarActionTooltip` still says when the log named nothing, and
  `CreateActivityAvatarFallback` names such a card "Avatar not named" with the source "None - VRChat's log did not name
  this avatar" and an explanation, instead of "Private or unlisted avatar / Looking it up…" for a row with nothing to
  look up. `OldAvatarChangedActivityCannotOpenTheAvatarPopup` becomes `AnAvatarRowWithNothingToLookUpOpensACardThatSaysSo`.
- **A nameless row with an id resolves.** `QueueLoggedAvatarLookup` used to refuse an empty name outright; it now accepts
  one when the row has an id, so the record's own name and picture fill the row (`ResolveLoggedAvatarAsync` already let an
  empty name pass `nameFits`).
- **Tests: 1157.** `ActivityFeedSnapshotTests` adds `AnOlderPageResolvesItsRowsFromTheirOwnId` (page 2 of saved rows with
  an id and no picture resolves after `NextPageCommand`) and `EveryAvatarRowOpensACardInsteadOfADeadButton`.

### What 1.0.171 changed

- **The instance Avatar filter borrowed the same way, and no longer does.**
  `InstanceActivityItem.SetPersonAvatarImage` took the player's profile avatar picture whenever the
  profile named the same avatar **or named none**, and an unnamed profile is exactly what a just-switched
  player's record looks like. It now draws that picture only when the profile names the avatar the log
  wrote; the id, its authoritative/current flags and the author are still taken, so View avatar opens the
  right record and a private avatar stays private. `InstanceActivityFeed.ResolvePageAvatarImages` no
  longer skips the name search because a profile answered - it skips it only when the row already has an
  avatar picture (`HasOwnAvatarImage`).
- **An id supplies the instance row's picture.** New `InstanceActivityFeed.SetAvatarIdImageResolver` +
  `InstanceActivityItem.SetOwnAvatarImage` (priority 3) ask for the picture of the row's own avatar id.
  `ActivityFeedViewModel.ResolveAvatarPictureByIdAsync` answers only when that record's name equals the
  name the log wrote, so a stale id (the avatar worn before the switch) is refused, not drawn. Wired for
  both the Instance tab and Context in `MainViewModel`.
- **Activity heals its rows faster.** A friend payload with an avatar id but no picture now still supplies
  the id (`ApplyKnownLoggedAvatar` no longer requires `ownAvatarUrl`), `ResolveLoggedAvatarAsync` accepts
  its record's picture on the name check alone when the id came with the row (a renamed creator no longer
  strands it), and the startup picture backfill is `MaxAvatarPictureLookupsPerPass` = 24 recent id-bearing
  rows instead of 12. That is what refills a row 1.0.170 cleared, once its record names its avatar.
- **Tests: 1155.** `InstanceActivityTests` adds `AProfileThatNamesNoAvatarCannotSupplyTheRowsPicture`,
  `ARowsOwnIdSuppliesItsPictureWhenTheProfileNamesNothing` and
  `AProfileThatNamesTheAvatarStillBeatsTheNameSearch`; 
  `ThePlayersOwnAvatarBeatsASameNamedAvatarFromTheSearch` becomes
  `AProfileThatNamesTheAvatarBeatsASameNamedAvatarFromTheSearch` and
  `AnAvatarFoundByNameCannotReplaceThePlayersOwnAvatar` becomes
  `AnUnnamedProfileAvatarCannotReplaceTheNameSearchedAvatar` - the old rule (an unnamed profile picture
  outranks the name search) is what this version removed.

### What 1.0.170 changed

- **A switch row can no longer borrow a person's picture from the store.** `ActivityStore.Normalize`
  hoisted every row's picture into `AvatarUrls` keyed by its avatar id **or, when it had none, by the
  friend's user id**, blanked the row's own copy, and `Load` put the shared one back. `TryAdd` keeps the
  newest row, so the person's *current* avatar picture came back on every older switch row of theirs -
  a borrow that re-created itself on every load. A switch row is now shared only by its own avatar id;
  the user-id fallback is for presence rows alone, on both the write and the read side.
- **`ActivityEntry.AvatarPictureSource` is persisted, and an unconfirmed saved picture is dropped.**
  Every picture this version takes records its source, so a loaded `AvatarChanged` row with a picture
  and no source was written by a build that could copy it off a friend record still describing the
  previous avatar. `ForgetUnconfirmedRowPictures` clears that picture (keeping the id and the row) and
  saves the cleanup. It no longer tests `AvatarIdIsCurrentAvatar`, which is not persisted, which is why
  1.0.169's cleanup never fired on a reload.
- **A saved row gets its picture back only from its own avatar.** `ResolveAvatarIdsFromLocalHistory`
  now fills a missing picture from a confirmed history row matching **both** the row's avatar id and the
  name VRChat's log wrote; a name-only match is limited to rows with no id. `HydrateAvatarNamesAsync`
  also re-reads up to `MaxAvatarPictureLookupsPerPass` (12) recent id-bearing rows with no picture, whose
  record name is the confirmation, so stored guesses heal over the next launches.
- **Every picture path labels itself.** `AddProfileAvatarChange` ("The picture VRChat reported for this
  avatar") and `MainViewModel`'s name-search write-back ("A public avatar index (by name and creator)")
  set a source now, so a reload keeps them and the card names them.
- **Tests: 1152.** `ActivityFeedSnapshotTests` adds `ASavedSwitchRowNeverBorrowsAnotherRowsPicture` (the
  store round trip that used to put one row's picture on the other) and
  `AReloadedRowTakesItsPictureBackOnlyFromItsOwnAvatar` (id + name, not the name alone).
  `AvatarChangeHistoryBackfillsAnIdFromTheRememberedPicture` now labels its saved picture, because an
  unlabelled one is exactly what this version drops.

### What 1.0.169 changed

- **A switch row no longer takes its picture from a friend record that does not name it.**
  `ApplyKnownLoggedAvatar` used to assign `entry.AvatarUrl` from `friend.CurrentAvatarThumbnailImageUrl`
  whenever the payload had no `currentAvatarName`, which is almost always. Right after a switch that
  payload still describes the avatar the player wore **before** it, so a row that says "Misu" drew the
  previous avatar's picture (and saved it to `activity.json`, so it stayed for hours). The picture is
  now taken only when the payload names the avatar the log wrote (`nameMatches`); the id, its
  authoritative flags and the author are still taken, so the row opens the exact avatar and a private
  avatar stays private.
- **The kept id is what confirms the picture.** `ResolveLoggedAvatarAsync` reads the row's id and takes
  the picture only from a record whose name equals the log's (or that has none), so a stale id that
  opens the previous avatar is refused instead of drawn. When the payload names nothing, the row falls
  through to this account's confirmed history under the same name and creator, which can still supply a
  picture without touching the id.
- **Saved rows are cleaned on load.** `ForgetUnconfirmedRowPictures` drops the picture of a loaded switch
  row that is authoritative, has a picture and no confirmed `AvatarPictureSource` (or the 1.0.167-1.0.168
  "VRChat did not report this avatar's name" note), saves the cleanup, and leaves the id, so hydration
  re-reads it on the three most recent rows. Existing borrowed pictures disappear on the next start.
- **Tests: 1150.** `ALoggedSwitchKeepsItsRecordsIdButNeverItsUnnamedPicture` (replaces
  `ALoggedSwitchUsesTheFriendsOwnAvatarInsteadOfSearchingItsName`, a picture is no longer taken from
  an unnamed record), `ALoggedSwitchesPictureComesFromTheRecordThatNamesIt` (the id's own record supplies
  it), `AReloadedRowDropsAPictureNoRecordEverConfirmed` (a saved guess is dropped, a confirmed picture
  stays).

### What 1.0.168 changed

- **The avatar card says where its picture came from.** `Avatar.PictureSource` (not serialized) is
  set by every path that builds or resolves an Activity card and is drawn as a `Picture` row in
  the details panel: the row's own picture, the player's own VRChat record, this account's saved
  avatar history, a public avatar index (by id, by name and creator, or by the row's picture), or
  none. `ActivityEntry.AvatarPictureSource` carries the same note per row (not persisted), set by
  `ActivityFeedService` ("the avatar they switched to"), `ApplyKnownLoggedAvatar` (record with or
  without the avatar's name, or saved history), `StampSelfSwitchAvatar`, `ResolveLoggedAvatarAsync`
  and `InstanceActivityItem` (instance rows). A right and a borrowed picture look identical, so the
  card names the source instead of asking the reader to guess.
- **A saved id whose record names a different avatar is never adopted.** `ResolveLoggedAvatarAsync`
  accepted the record it read by id on the author check alone and then renamed the row to that
  record's avatar. An id captured from a friend payload that had not caught up opens the avatar the
  player wore *before* the switch, so the row drew the previous avatar's picture and changed its
  own name. The record's name must now match the one VRChat's log wrote (`nameFits`), and a private
  answer is held to the same rule.
- **Tests: 1148.** `MainViewModelSectionTests` adds `TheCardNamesWhereItsPictureCameFrom`;
  `ActivityFeedSnapshotTests` adds `ARecordNamingAnotherAvatarNeverRenamesTheSwitch` (a saved row
  whose id opens "Old Avatar" keeps the log's name).

### What 1.0.167 changed

- **A card never borrows an unrelated avatar from the player's history.**
  `MainViewModel.ResolveActivityAvatarImage` filled a row's missing picture with the history
  row whose `LastSeen` was nearest the event's time, whatever that avatar was called. That is
  how an "FND" card drew the room-shaped avatar the player had worn minutes earlier while
  VRChat's own panel showed the real FND. It now takes only a row that is confirmed
  (`FriendAvatar.IsConfirmed`), carries an id, has the exact name the log wrote and a creator
  that fits; with none it returns no picture, and the locked card says so. This feeds
  `CreateActivityAvatarFallback`, `PrivateActivityAvatar`, `UnavailableActivityAvatar` and
  `LockedActivityAvatar`, so the Activity page and the instance Avatar filter agree.
- **A row's own picture is not replaced by the profile's unnamed avatar.**
  `ActivityFeedViewModel.ApplyKnownLoggedAvatar` accepted the friend's current record when
  VRChat omitted that avatar's name, and overwrote the picture the row already drew. The row's
  picture is the one the switch is about; a different file id now stops the profile from
  claiming that row (`ImageUrlHelper.PicturesDiffer`, which only counts two different VRChat
  file ids as different).
- **The locked card explains a missing picture.** `LockedActivityAvatar` says why no picture
  is shown when there is none instead of claiming "this is the picture the row has".
- **Tests: 1146.** `MainViewModelSectionTests` adds
  `ACardNeverBorrowsAnUnrelatedAvatarFromThePlayersHistory` and
  `ACardDrawsTheHistoryAvatarUnderTheNameTheLogWrote`. Note `InstanceActivityTests`'
  `ThePlayersOwnAvatarBeatsASameNamedAvatarFromTheSearch` and
  `AnAvatarFoundByNameCannotReplaceThePlayersOwnAvatar` pin the opposite rule for the instance
  box: the profile's own avatar picture outranks a name search even when its name is unknown,
  because the search can answer with a namesake. Do not tighten that path.

### What 1.0.166 changed

- **A switch with no creator cannot borrow a same-named avatar's picture.**
  `ActivityFeedViewModel.ResolveLoggedAvatarImageAsync` asked the session cache for the avatar of
  that name before any search. `AvatarLookupCache.FindByName` answers with whatever record was
  cached under the name, and `ImageUrlHelper.AuthorFits` returns true when either side has no
  creator - so a log line that printed only a name adopted the picture and record of an avatar
  cached for somebody else. That is the row drawing a stranger's avatar. A switch with no creator
  now returns no picture, and the row keeps the picture its own record gave (or a face, which the
  tooltip labels as the profile picture) instead of standing in another avatar's artwork.
- **Saved history rows now say whether a record ever confirmed them.** `FriendAvatarStore` rows
  carry `authorName` and `confirmed`; `Observe`/`ObserveAll`/`RememberDetails` write the creator
  and confirm the row, because their caller read the player's own record or a record matched by
  its picture. Rows written before this version have no flag, and the old name-search guesses look
  exactly like them, so `ApplyKnownLoggedAvatar` and `ResolveAvatarIdsFromLocalHistory` no longer
  let an unconfirmed row name a switch from its name alone; a creator that disagrees also refuses
  it. Nothing is deleted: an unconfirmed row still shows on the profile, and the next record-backed
  observation confirms it. `FriendAvatarStore.PruneUnusable` drops only rows with no id, picture or
  name, which could never be shown or checked. `CountByConfirmation` reports confirmed versus
  legacy rows.
- **Every picture decision is written to `%LOCALAPPDATA%\VrcCompanion\avatar-pictures.log`.**
  `Services/AvatarPictureDiagnostics` appends one bounded line per decision (stage, user, avatar,
  creator, picture file id, reason): `activity-row` for the row's own current-avatar thumbnail,
  `person-record`/`history`/`picture-index`/`row-record`/`row-public-id`/`row-refused`/
  `row-name-search` while a row resolves, `popup-*` for the details card, `name-picture` for the
  instance box's name lookup and `instance-row` for the picture a row finally draws. It exists
  because a right and a wrong picture cannot be told apart in the window; deleting the file is
  always safe. Keep it bounded (`MaxBytes`) and out of the drawing path.
- **Tests: 1144.** `ActivityFeedSnapshotTests` adds
  `AnAuthorlessSwitchDoesNotTakeAnotherAvatarsCachedPicture`,
  `EachAvatarRowDrawsThatPlayersOwnCurrentAvatarPicture` and
  `AnAvatarRememberedBeforeRowsWereConfirmedDoesNotNameASwitch`; `FriendAvatarProfileTests` adds
  `AVrchatRecordConfirmsAHistoryRowAndRemembersItsCreator`.

### What 1.0.165 changed

- **A saved avatar id is validated against the log's creator before it is accepted.** An id from
  an earlier row (local history, a cached resolution or an index picture match) can belong to a
  different avatar that shares the name. `MainViewModel.ActivityAvatarAuthorFits` and
  `ActivityFeedViewModel.AvatarAuthorFits` require `ImageUrlHelper.AuthorFits` on every record
  read by id, and `InstanceActivityItem.SetPersonAvatarImage` refuses a profile avatar whose
  creator disagrees with the log. A missing creator on either side is not a contradiction.
- **Private is only for the player's current record.** `ActivityEntry.AvatarIdIsCurrentAvatar`
  (not persisted) is set by the paths that read the player's current VRChat record: the person
  lookup (`InstanceActivityItem.SetPersonAvatarImage`), the friend/account record
  (`ApplyKnownLoggedAvatar`, `StampSelfSwitchAvatar`), the detected friend update
  (`ActivityFeedService`) and the fresh `/users/{id}` read in `ResolveActivityAvatarAsync`. When
  VRChat refuses the record, only such an id gets `PrivateActivityAvatar`; a history id gets
  `UnavailableActivityAvatar` with the row's picture, and a public record that failed the author
  check is not opened either.
- **Tests: 1140.** `MainViewModelSectionTests` adds
  `ASavedIdThatIsRefusedIsUnavailableRatherThanPrivate`,
  `ACurrentAvatarIdWithoutAPictureStillOpensAsPrivate` and
  `AnIdWhoseRecordIsByAnotherAuthorIsNotAccepted`; `InstanceActivityTests` adds
  `AProfileAvatarByAnotherCreatorDoesNotClaimTheSwitch`.

### What 1.0.164 changed

- **A private avatar keeps its own identity, picture and status.** VRChat names an avatar in its
  log but never its id or creator, and avatar names are not unique: two players in one instance
  can wear two different avatars called ":3". A row whose id came from the player's own record
  (`ActivityEntry.AvatarIdIsAuthoritative`) now opens exactly that record. When VRChat refuses it,
  the popup shows that avatar's picture and says Private instead of falling through to a public
  index and opening a namesake. `MainViewModel.PrivateActivityAvatar` is that card; do not replace
  it with a name search, because a name cannot tell the two avatars apart.
- **The log's creator belongs to the player's own switch, not to the avatar's name.**
  `VrChatLogPlayerService` and `VrChatLogAvatarService` pair the `Unpacking Avatar (name by
  creator)` line with the switch beside it, whether the log wrote the unpack first or the switch
  first (`_avatarAuthorByPlayer`, `_authorsByPlayer`). A creator seen for another player's load is
  no longer reused for every later avatar that shares the name; an unpaired switch has no creator,
  which is the honest answer. `VrChatLogPlayerService.Current()` reads the per-player map for both
  the roster and the switch list, so a row and its popup agree.
- **A name search is never stored as the friend's avatar history.** `RememberDetails` ran with a
  name-search guess under the friend's user id, so the wrong avatar became that friend's history
  and every later row could resolve to it. Only an id confirmed by the player's own record or by
  a picture match is remembered now.
- **A lookup that answers with a different picture is rejected.** Both `MainViewModel`'s and
  `ActivityFeedViewModel`'s name resolvers require the record to show the picture the row already
  draws (`VrcApiClient.AvatarPictureMatches`), and never overwrite that picture with the record's.
  A bare name with no creator no longer falls back to any same-named public avatar.
- **A stale profile does not claim an older switch.** `InstanceActivityItem.SetPersonAvatarImage`
  takes the profile's avatar id, name and picture only when the profile does not name an avatar or
  names the same one the log did, so a player who has since switched does not stamp their new
  avatar onto an older row. The id is still taken without a picture: that is exactly the private
  case, and the popup reports it as private.
- **Tests: 1136.** `InstanceActivityTests` adds
  `AnAuthorFromAnotherPlayersAvatarLoadIsNotAttachedToASharedName` and
  `AProfileNamingAnotherAvatarDoesNotClaimTheSwitch`; `MainViewModelSectionTests` adds
  `APrivateAvatarThePlayerWearsIsNotReplacedByAPublicAvatarWithTheSameName` (VRChat refuses the
  id, a public namesake answers every name search, and the popup still opens the private avatar
  with its own picture).

### What 1.0.163 changed

- **REJOIN WORLD after the game closes.** `RejoinWorldAsync` used to ask `ResolveLiveLocationAsync`,
  which with VRChat closed answered from the loaded instance and then the account's location. The
  app stops updating both when the client exits, so a rejoin could launch a world from an hour
  earlier. The order is now the game log first (logs are written per run, so their last `Joining`
  is the instance the last run ended in), then the newest session in `InstanceHistoryStore`
  (`NewestRejoinSession`, which also names the world), then the loaded instance and the account
  location. A quit from the menu writes `OnLeftRoom`, so the log has no room there and history
  supplies the last world. `LaunchLocationAsync` still handles private instances through the
  short-name/self-invite path.
- **"You are here" cannot outlive the game.** `KnownCurrentWorldId` and `ResolveCurrentWorldIdAsync`
  answer only while `VrChatLogPlayerService.IsGameRunning`: with the client closed the account is in
  no world, and neither a loaded instance nor a location read from the log may mark one. The badge
  tests now run a real temp log with the game up instead of setting `CurrentUser.Location` with the
  game down (that API fallback was 1.0.134's compromise, and it is what kept a stale badge alive).
- **A closed run is forgotten.** `ApplyObservedCurrentLocation` remembers which account the log or
  the realtime pipeline spoke for (`_liveRunAccountId`) and the room it taught (`_observedLocation`).
  When the shell polls and finds VRChat gone (`ForgetClosedRunAsync`, called from the 15 s history
  tick and from `ResolveCurrentWorldIdAsync`), it sets that observed location to `offline`, clears
  the resolved world and re-reads `InstanceViewModel`, which drops a loaded instance. The session
  itself stays in history, which is where REJOIN reads it. `InstanceViewModel.RefreshLiveStateAsync`
  still leaves a seeded instance alone when no source knows a location: that is a different case
  from a run that ended, and `TheWindowLabelsYouAreHereAndPagesLongInstanceLists` depends on it.
- **Tests: 1133.** `WorldCurrentInstanceTests` adds `RejoinTargetsTheLastLoggedInstanceAfterTheGameClosed`
  (log at the new world, account still holding the old one, game closed) and
  `RejoinFallsBackToTheNewestSessionWhenTheGameClosedInTheMenu` (a seeded history row with no log),
  and `WorldsTabFollowsJoinsLeavesAndSwitchesWithoutSearch` now asserts the badge clears when the
  game stops and comes back when it starts again. `TestHooks.InstanceHistory` is the seam a test
  uses to seed the shell's own history store.

### What 1.0.162 changed

- **A rejoin shows everyone's avatar again.** VRChat writes `Switching <player> to avatar …` only
  when it loads an avatar, and a rejoin usually reuses the avatars already in memory, so the
  instance activity box's Avatar filter showed only the two players who happened to switch (2 of
  43 events) even with a full instance. `VrChatLogPlayerService` now keeps `_avatarNames` and
  `_avatarAuthors` across a room change (which avatar a player wears is not room state) and, when
  a player joins, records the avatar they were last seen wearing stamped with the join. A real
  switch line that follows the join is folded into that row by `RecordAvatarChange`, which also
  drops a repeated switch line for the same avatar, so no player is listed twice. The roster's
  own avatar map (`VrChatLogSnapshot.Avatars`) reads the same dictionary, so it keeps them too.
- **Tests: 1131.** New: `RejoiningShowsEveryAvatarAgainWithoutDuplicatingTheSwitch`
  (`InstanceActivityTests`: leave, rejoin, the avatar row comes back at the join time and the
  following switch line adds nothing).

### What 1.0.161 changed

- **The profile's avatar author reaches the Activity and instance Activity popups.** VRChat's
  log only prints an author on the `Unpacking Avatar (name by author)` line it writes when it
  loads an avatar, so a switch to an avatar already cached in the session has a name and no
  author - which sent the row into `nameOnly` and the locked card even though VRChat's user
  record knows the author. `VrcUser` now reads `currentAvatarAuthorName`,
  `InstanceActivityFeed.PersonLookup` carries it, and
  `InstanceActivityItem.SetPersonAvatarImage` writes it into the row's `ActivityEntry` (only when
  the profile names the same avatar the row is about). `ActivityFeedViewModel.ApplyKnownLoggedAvatar`
  fills it for the Activity page, and its queued lookup now passes the filled author instead of
  the log's empty one. With a name and an author, `ResolveActivityAvatarByNameAsync` finds the
  record by both and still refuses another author's avatar.
- **The instance feed no longer throws away a picture-less profile lookup.**
  `ResolvePersonImageAsync` kept a `PersonLookup` only when VRChat gave the avatar's picture, so
  exactly the name-only case (name and author known, picture not) was discarded. The lookup is
  kept now; its id still only becomes authoritative with a picture, and its author is only taken
  when the profile names the avatar this row is about.
- **Tests: 1130.** New: `TheProfilesAvatarAuthorReachesThePopupForALogRowWithoutOne`
  (`InstanceActivityTests`: a log row with no author gets the profile's author on its popup
  entry).

### What 1.0.160 changed

- **A custom profile image can no longer relock a public avatar.** 1.0.159 compared the
  index record with the card's own picture, but a card whose picture is profile artwork (icon,
  profile-picture override, or artwork VRChat echoed into the avatar image fields) has a file id
  of its own, so the comparison rejected the correct record. `FriendDetailViewModel` now passes
  only `TrustedAvatarPicture`: the profile's current-avatar image for the current row, and never
  a URL that matches the profile artwork. With no trusted picture the id alone decides, which is
  the behaviour 1.0.158 had. The Activity popup and logged rows likewise pass a picture only when
  the id came with it from the player's own record (`AvatarIdIsAuthoritative`); a name-search
  guess must not lock a correctly identified avatar.
- **A name-only row can open the public avatar its picture belongs to.** 1.0.157 locked every
  row that had an avatar name but no id and no author, which left a public avatar such as
  "Hays 2.0 (mixed)" on the unavailable card. `MainViewModel.ResolveActivityAvatarByPictureAsync`
  now asks the public indexes for the row's own picture file and accepts only a record that
  carries that same picture; a namesake with a different photo still cannot answer, and the row
  still never runs a name search. VRChat's record is used when it answers; the public index
  record stands when VRChat will not expose it. No picture match means the row stays locked as
  before.
- **An open avatar popup is not blanked by the library refresh.** `AvatarViewModel.LoadLibraryAsync`
  replaced `SelectedAvatar` with `_library.FirstOrDefault(id match)`, which is null for another
  player's avatar and for a locked record with no id, so a background refresh could empty a popup
  that was already open (and stop a late resolution from landing). It now only replaces the row
  when the library actually has that id.
- **avtrDB answers the app again.** `api.avtrdb.com` returned 403 to the old
  `VrcCompanion/1.0 contact@…` user agent, and avtrDB is the first name index every lookup asks.
  Measured against both index hosts, `KawaiiVrc/{version} (contact@vrccompanion.app)` is accepted
  by avtrDB and by avtr.icu (which requires the contact), so `CreateCommunityHttp` now sends that
  form, with the version read from the assembly.
- **Tests: 1129.** New: `ANameOnlyRowOpensThePublicAvatarItsPictureBelongsTo`
  (`MainViewModelSectionTests`, a name-only row whose index record carries its picture opens as
  public with zero name searches) and `ACustomProfileImageNeverDecidesWhetherTheAvatarIsPublic`
  (`FriendAvatarProfileTests`, artwork echoed into the avatar fields still opens by id).

### What 1.0.159 changed

- **An index record confirms an avatar only when its picture agrees too.**
  `VrcApiClient.FindPublicAvatarByIdAsync` took the id and returned the first index row that
  carried it, so a row for the same id that drew a different picture was accepted as the avatar.
  It now also takes the picture the caller already has for that id (`FriendDetailViewModel`
  passes the card's image, the Activity popup and logged rows pass the row's picture) and
  `AvatarPictureMatches` requires the same VRChat file id when both sides carry one. A record
  showing another avatar's picture is not this avatar and leaves the card or row unresolved; a
  missing picture on either side is not compared, so an id-only lookup still works.
- **The speculative avtr.icu id route is gone.** 1.0.158 asked avtr.icu's `/resolve` map with an
  `avtr_…` id as a shortcut. Measured against the live index: `/search?search=avtr_…` returned
  the exact record for three real "Frost" ids on every try (3/3, `releaseStatus: public`, with
  the picture's file id), while `/resolve` returned the record twice and `{}` on the next two
  attempts with the same id. The map route was removed; the federated search asked with the id
  is the one verified path. `FindPublicAvatarByIdAsync` writes the source that answered (or that
  none did) to the debug log.
- **Tests: 1127.** New: `AnIndexRecordMustShowTheAvatarsPictureAndNotJustItsId`
  (`FriendAvatarProfileTests`: the same id with another picture is rejected, with the avatar's
  own picture it is the record). `RefusedAvatarIdHandler`'s record now draws the row's picture,
  because the id and the picture have to agree for it to count.

### What 1.0.158 changed

- **A refused avatar id is confirmed in the public indexes before its card is locked.**
  `FriendDetailViewModel.ResolveAvatarAsync` called `MarkUnavailable()` the moment VRChat
  answered 403/404 for the id, so a public avatar whose record VRChat would not expose became
  the locked "Avatar unavailable" card - the one a reader saw on a friend's profile while the
  avatar was public in Avatar Search. `VrcApiClient.FindPublicAvatarByIdAsync` now asks the
  avtr.icu id map and the federated indexes for the id itself (and, as a last chance, a name
  search filtered to the same id), and only a record carrying that exact id counts, so a
  namesake or a picture match can never unlock a card. `ConfirmPublicAvatarAsync` applies a hit
  to the card and the store; the id is only locked when no public index knows it. The same
  confirmation runs for a stored "private" label that was never confirmed
  (`IsPrivacyUnverified`) and for the plain id path before `MarkUnavailable`.
- **The Activity popup and logged rows ask by id before any name search.**
  `MainViewModel.ResolveActivityAvatarAsync` and
  `ActivityFeedViewModel.ResolveLoggedAvatarAsync` already had the row's id, but a refused
  record sent them into the name-index search, which can answer with a different avatar that
  shares the name. Both now resolve that exact id in the public indexes first.
- **The instance Avatar filter pictures a profile avatar by its id.**
  `MainViewModel.FindActivityPersonAsync` used the profile's avatar picture and, when VRChat
  omitted it, fell back to the name search; it now resolves the named id in the public indexes
  and hands that picture, id and name to `InstanceActivityFeed.PersonLookup`.
- **Tests: 1126.** New: `ARowOpensThePublicAvatarByItsIdWhenVrchatRefusesTheRecord`
  (`MainViewModelSectionTests`, a 404 record plus an index that lists the id, with a namesake
  in the same result set) and `RefusedAvatarIdStillOpensAsPublicWhenThePublicIndexListsIt`
  (`FriendAvatarProfileTests`, the profile card is public instead of locked).

### What 1.0.157 changed

- **A name-only row with no author opens a locked record, not a public namesake.**
  `ResolveActivityAvatarAsync` searched the public indexes whenever a row had a name, so a
  private DAVINA could open a public "Davina by _Jamuu". `nameOnly` (has an avatar name, no
  id at all, and no `AvatarAuthor` from the log) now skips the id lookup, the name search and
  the community image index, and returns `LockedActivityAvatar`: the row's own picture, its
  name, `ReleaseStatus = "unavailable"`, an empty id, and a description saying why. Author
  rows still resolve by name and author; id rows still open their record untouched.
  `AvatarChangedNameOnlyOpensAndResolvesThePublicAvatar` now supplies the log's author (it pins
  the author-matched path), and `ANameOnlyRowWithoutAnAuthorKeepsItsPictureAndLocksTheRecord`
  pins the locked path with a namesake probe handler asserting zero searches and zero avatar
  reads.
- **Tests: 1124.**

### What 1.0.156 changed

- **A same-named avatar by another author is no longer accepted.** `PickMatchingAvatar`
  (`ActivityFeedViewModel`) and `PickActivityAvatarByName` (`MainViewModel`) returned
  `authorMatch ?? candidates[0]`, so a log line "now wearing X by A" whose real avatar was
  private resolved to "X by B" - another player's avatar - for both the row picture and the
  popup. They now accept an author match or a record with no author, never another author's
  avatar. `ImageUrlHelper.AuthorFits` is the shared rule (tolerant of "Jamuu"/"_Jamuu"),
  and both `AvatarLookupCache` name shortcuts are gated by it too.
- **A self log row receives the account's own avatar when `/auth/user` catches up.**
  `ActivityFeedViewModel.ApplyCurrentUser` used to drop the duplicate profile row and leave
  the log row on its name-search guess; `StampSelfSwitchAvatar` now copies the account's
  id, name and picture onto that recent row and marks `AvatarIdIsAuthoritative`.
- **The instance box re-reads a player when the account's avatar changes.**
  `InstanceActivityFeed.RefreshPerson` drops the cached person/avatar lookup so
  `FindActivityPersonAsync` (which now answers for the signed-in account locally, no
  request) can replace a search guess with the profile's own avatar.
- **Tests: 1123.** New: author mismatch resolves nothing while a matching author still
  does (`ActivityFeedSnapshotTests`), the account catching up stamps the self row, and
  `RefreshPerson` replaces a search guess with the own avatar (`InstanceActivityTests`).

### What 1.0.155 changed

- **Activity's logged switch rows use the friend's own avatar record too.**
  `ActivityFeedViewModel.ApplyKnownLoggedAvatar` only trusted `friend.CurrentAvatar` when
  `CurrentAvatarName` equalled the log's name, and VRChat's user payload usually omits that
  name, so the row fell through to `QueueLoggedAvatarLookup`'s public name search - a namesake
  could win the row picture and View avatar. It now accepts an unnamed profile avatar when the
  profile has a picture, sets `ActivityEntry.AvatarIdIsAuthoritative` (so 1.0.154's popup opens
  that id without a search) and the picture. A profile naming a *different* avatar still falls
  through (that record is about another switch, and trusting it would draw the previous
  avatar), and a picture-less private avatar keeps the old name/history fallbacks.
- **Tests: 1120.** `ActivityFeedSnapshotTests` adds the unnamed-profile row (own id, picture and
  authoritative flag, log name kept) and the record-naming-another-avatar case (no id claimed,
  normal name fallback).

### What 1.0.154 changed

- **View avatar opens the avatar the row picture came from.** 1.0.153 fixed the picture but the
  popup still resolved the log's name through the public search, so a row for "DAVINA" could
  open a different DAVINA. `PersonLookup` now also carries `CurrentAvatar` and
  `CurrentAvatarName`; `InstanceActivityItem.SetPersonAvatarImage(url, id, name)` writes them to
  `AvatarEntry` and sets the new `ActivityEntry.AvatarIdIsAuthoritative` (not persisted, the row
  re-resolves it live). `MainViewModel.ResolveActivityAvatarAsync` then accepts the id's record
  without the name check and skips `ResolveActivityAvatarByNameAsync`, so the popup's details
  match the row. A non-authoritative id keeps the old name search untouched.
- **Tests: 1118.** `InstanceActivityTests` 39 (the entry carries her own id and name) and
  `MainViewModelSectionTests.AvatarRowOpensThePlayersOwnAvatarInsteadOfASameNamedOne` (the popup
  opens her id and the API handler sees zero name searches while its search would have answered
  a different avatar).

### What 1.0.153 changed

- **An avatar row's picture is the player's own avatar, not a same-named stranger's.**
  VRChat's log names the avatar but never its id or author, and
  `ActivityFeedViewModel.ResolveLoggedAvatarImageAsync` searches a public index by name, so a
  row for "DAVINA" could draw a different DAVINA. `PersonLookup` now also carries
  `AvatarImageUrl` (`CurrentAvatarThumbnailImageUrl` → `CurrentAvatarImageUrl` from the
  player's user record - the picture `ActivityFeedService.AvatarChangeThumbnailUrl` draws),
  and `InstanceActivityItem.SetPersonAvatarImage` gives it priority 2 over the name search's
  1 (`ApplyAvatarImage` ignores a lower priority once a picture is set). The name search is
  only started after the player's record answers and has no avatar picture
  (`_personAvatarLookupsDone` gates it), so the ambiguous lookup is usually not made at all.
  The person icon (priority 0) still only fills an empty slot.
- **Tests: 1116.** `InstanceActivityTests` 38 (new: her own avatar beats a same-named search
  hit and the search is never asked; a later name-search answer cannot replace it; a profile
  without an avatar picture still lets the search paint the row).

### What 1.0.152 changed

- **A name-only avatar row gets the Profile action too.** `CanOpenProfile` read only the log's
  `UserId`, so a switch line without an id hid the action even when the person could be
  identified. `InstanceActivityFeed.PersonLookup` now carries the user id as well as the
  picture; `MainViewModel.FindActivityPersonAsync` fills it from `GetUserAsync` or the exact
  display-name search, and `InstanceActivityItem.SetUserId` stores it (it never overrides the
  log's own id and updates a cached `AvatarEntry`). Rows nobody matches keep Profile hidden on
  purpose: opening a same-name stranger's profile is worse than no action.
- **Tests: 1113.** `InstanceActivityTests` 35 (new: a name-only row gets `CanOpenProfile` and an
  `AvatarEntry.UserId`; an unmatched name keeps the action hidden).

### What 1.0.151 changed

- **The avatar row draws the avatar, the person picture is only a filler.** 1.0.148/1.0.150 made
  the person's picture win, so a row that says "now wearing hexpie outlaw" could show a face that
  is not hexpie outlaw. `InstanceActivityItem.SetAvatarImage` now always wins and
  `SetPersonImage` only fills an empty slot; `InstanceActivityFeed.Rebuild` and
  `ResolvePageAvatarImages` try the avatar first and the person last. The avatar lookup must
  still start when a person picture is already on the row - the guard that skipped
  `HasAvatarImage` rows is what kept the fallback on screen. `ActivityEntry.AvatarUrl` is filled
  from the avatar picture (never the person's), so the View avatar popup shows the avatar.
- **Activity's detected avatar changes no longer fall back to the user icon.**
  `ActivityFeedService.AvatarChangeThumbnailUrl` used the friend's profile icon as its last
  resort, which is how a private or stale avatar came to look like the face the player wore.
  It returns an empty picture instead.
- **Tests: 1111.** `InstanceActivityTests` 33 (renamed the precedence case; new: an avatar
  picture replaces a person fallback that arrived first, and the avatar popup gets the avatar's
  own picture).

### What 1.0.150 changed

- **The person fallback for rows without a roster profile.** Activity always has a friend
  record, so its switch rows always draw a face; an instance switch line can carry no user
  id, and then `PlayerThumbnail` returns null. `InstanceActivityFeed.SetPersonLookup` lets
  the shell answer that miss: `MainViewModel.FindActivityPersonImageAsync` fetches the user
  by id (or searches the exact display name when there is none) and returns
  `ImageUrlHelper.PersonThumbnailUrl`. Both feeds get it, and the result is cached by id or
  name so each row asks once. The avatar-name lookup still runs in parallel and fills the
  slot if the person cannot be found. Do not remove this fallback: it is what makes a
  private-avatar row look like Activity.
- **Tests: 1109.** `InstanceActivityTests` 31 (new: a name-only row gets the person's
  picture and passes the empty id and the name; a failed person lookup falls back to the
  avatar picture).

### What 1.0.149 changed

- **No letter placeholder in an avatar row.** 1.0.148 put the display name's initial inside the
  slot while the picture was unknown; the Activity page has no such placeholder, so the two still
  looked different. `InstanceActivityItem.AvatarInitial` is gone and the slot draws only
  `AvatarImageUrl`. An unresolved avatar is an empty round slot - the same as Activity - and the
  picture replaces it when the person or avatar lookup answers. Do not add a letter, glyph or
  chip inside the slot: a missing icon is not a different kind of row.
- **Tests: 1107.** `InstanceActivityTests` pins that an unresolved avatar keeps the slot, never the
  chip, and has no letter of its own.

### What 1.0.148 changed

- **The instance box draws the person, not the switched avatar.** The Activity page's round row
  picture comes from `ImageUrlHelper.PersonThumbnailUrl` (profile icon → profile picture → current
  avatar thumbnail, the order the page already used). `InstanceActivityFeed` now takes a
  `SetPersonImageResolver` and prefers that picture on every avatar row;
  `InstanceActivityFeed.PlayerThumbnail` resolves it from the roster by user id, or by display
  name when VRChat's log gave no id. `InstanceViewModel` and `ContextViewModel` hand in their own
  `Players`, so no second API call and no new lookup path - the box uses the same faces the
  roster shows. The changed-avatar name lookup stays as the fallback for a player with no
  profile picture, and the initial covers the rest.
- **A roster picture that arrives later reaches the cached rows.** `InstanceActivityFeed.RefreshPictures`
  runs from `InstanceViewModel.ReplacePlayers` and from `SetPersonImageResolver`; rows are cached,
  so a profile loaded after the log line has to be pushed in. `SetAvatarImage` will not overwrite
  a person picture, while `SetPersonImage` always wins.
- **Tests: 1107.** `InstanceActivityTests` pins that the person's picture beats the changed
  avatar and skips that lookup, that `PlayerThumbnail` matches by id and by name, and that a
  person picture arriving after the rows lands on the cached row.

### What 1.0.147 changed

- **An avatar row never falls back to the text chip.** 1.0.145 kept the AVATAR chip until the
  avatar's picture resolved, which left one chip among pictures whenever an avatar was private or
  absent from the public indexes. `InstanceActivityItem.ShowAvatarIcon` is now true for every
  avatar row, and the slot draws `AvatarInitial` (the display name's first character, surrogate
  pair kept) under `AvatarImageUrl`, so the row is always the same round slot the Activity page
  draws. `ShowKindPill` is now only for joins, leaves and Udon. Do not put the chip back on an
  avatar row: a missing picture is a normal state, not a different kind of row.
- **Tests: 1104.** `InstanceActivityTests` asserts an unresolved avatar still shows the slot, keeps
  the person's initial and never the chip.

### What 1.0.146 changed

- **A pager can reset only its own list.** `ScrollViewerBehavior.ResetPageScroll` resets the list
  bound to the page plus every `ScrollViewer` above the pager, which is right when the pager ends
  a section page but wrong for the instance activity box: it sits inside Context's long page, so
  Previous/Next and a filter change scrolled the whole Context tab to the top. `ListPager` grew
  `ResetListOnly`, which calls the new `ScrollViewerBehavior.ResetListScroll` instead: only the
  `ItemsControl` whose `ItemsSource` is the page's own `Items` moves. `Controls/InstanceActivityView`
  sets it on its pager. Every other pager keeps the page-wide reset.
- **Tests: 1104.** `PagingScrollTests.APagerInsideALongerPageResetsOnlyItsOwnList` scrolls an outer
  page and an inner list, pages the list, then asserts the list is back at its first row while the
  outer offset did not move.

### What 1.0.145 changed

- **An avatar row's icon is the avatar.** `InstanceActivityItem.AvatarImageUrl` now carries the
  switched-to avatar's picture, and `Controls/InstanceActivityView` draws it in the badge column in
  place of the AVATAR chip, the way the Activity page draws an "Avatar changed" row. The chip stays
  while the picture is unresolved (or when there is none), so the column is never blank.
- **The picture comes from the Activity page's own lookup, not a second one.**
  `ActivityFeedViewModel.ResolveLoggedAvatarImageAsync(name, author)` reuses the search that page
  already runs for logged switches: the shared `AvatarLookupCache` first, then the public avatar
  index, VRChat's search and the other indexes. The public index remains the source of truth so a
  private same-name duplicate never wins. `MainViewModel` hands that method to both instance feeds
  (`ContextViewModel.ActivityFeed` and `InstanceViewModel.ActivityFeed`); the world dialog shares
  the Instance tab's feed, so all three surfaces follow.
- **Only visible rows are looked up, and each name once.** `InstanceActivityFeed` resolves the rows
  on the current page (and again when paging moves the page token), caches the URL by name and
  author, and applies it to every row that names that avatar. A failed lookup is not retried, and
  no lookup runs when no resolver is installed (the bare feeds in tests).
- **Tests: 1103.** `InstanceActivityTests` pins the image replacing the chip on an avatar row only,
  one lookup for two rows with the same avatar, the chip remaining for an unresolved avatar, and
  the shared resolver returning a cached picture with zero HTTP requests.

### What 1.0.144 changed

- **The activity box tags your own rows YOU.** `InstanceActivityFeed.SetSelf(userId, displayName)`
  remembers the signed-in account, and `InstanceActivityItem.IsSelf` puts the Activity page's own
  YOU badge on that account's joins, leaves and avatar switches in all three surfaces. Context feeds
  it from `_accountUserId`/`_accountName` in `ContextViewModel.ApplyActivity`; the Instance tab and
  the world dialog share one feed, filled by `InstanceViewModel.ApplyActivityFeed` from
  `_lastCurrentUser`/`_api.CurrentUser`. When both ids are known the id decides, so a player with
  the same display name is never tagged; when VRChat's switch line omits the id, the display name
  is the fallback. `SetSelf` clears the row cache because the YOU flag is baked into cached rows.
- **Tests: 1099.** `InstanceActivityTests` pins mine-versus-theirs by id, the name-only avatar
  fallback, a tag that arrives after the rows were built, both feed owners, and the single YOU
  badge in a real window.

### What 1.0.143 changed

- **Avatar switches are instance activity too.** `VrChatLogPlayerService` records
  `VrChatLogActivityKind.AvatarChanged` from the same `[Behaviour] Switching <player> to avatar
  <name>` line it already parsed for the roster, with the player's id resolved from the roster and
  the author from that avatar's `Unpacking Avatar (name by author)` line. VRChat's log names the
  avatar and never its id, so the row carries a name and resolves the way the Activity page's
  name-only rows do.
- **The box's avatar rows run the Activity page's own commands.** `InstanceActivityItem.AvatarEntry`
  builds the `ActivityEntry` those commands take, and `Controls/InstanceActivityView` binds
  "View avatar" to `MainViewModel.OpenActivityAvatarCommand` and "Profile" to
  `OpenActivityUserCommand` through `AncestorType=Window`. Do not add a second resolver: the
  name-only lookup, the placeholder popup and the private/unavailable handling already live there
  and are tested.
- **The filter has an Avatar chip.** `InstanceActivityFeed` filters All / Joined / Left / Udon /
  Avatar, and the chip re-pages the rows the feed already cached.
- **Tests: 1093.** `InstanceActivityTests` adds the log line (player, name, author and id), the
  Avatar filter, the row's `ActivityEntry` opening the shared avatar popup through the shell's own
  command, and a real window showing both actions on an avatar row.

### What 1.0.142 changed

- **The activity box is one control, drawn in three places.** `ViewModels/InstanceActivityFeed` holds
  the list, the filter (All / Joined / Left / Udon), the eight-row page and the row cache;
  `Controls/InstanceActivityView` draws it. Context (`ContextViewModel.ActivityFeed`), the Instance
  tab (`InstanceViewModel.ActivityFeed`, bound as `{Binding InstanceViewModel.ActivityFeed}` because
  that page's DataContext is the shell) and the world dialog's Players panel
  (`WorldDialogViewModel.ActivityFeed`, the Instance tab's own feed, passed by `OpenWorld`) all bind
  the same control. Do not copy the markup into a surface: the second copy is how the filters
  drift apart.
- **The box updates without the page reloading.** `ObserveContextLogSnapshot` used to fold
  `ActivityRevision` into the roster signature, so any Udon line made Context queue a full live
  refresh (`QueueContextLiveRefresh` - an instance read). The signature is the roster alone again,
  and a revision that moved on its own goes through `MainViewModel.UpdateContextActivity`, which
  calls `ContextViewModel.ApplyActivity` and nothing else. `QueueContextLiveRefresh` is for roster
  changes only; a world that writes Udon events every few seconds must never turn into an API call.
- **A repeated Udon line is one row.** `VrChatLogPlayerService.RecordActivity` folds a consecutive
  identical Udon line into the row above it (`RepeatCount`, and the newer time), so the 100-row cap
  holds events instead of a world's loop, and the row shows `x N`. Non-consecutive repeats stay
  separate rows, which is what a timeline should show.
- **Every stamp on the three surfaces is 12-hour.** `InstanceActivityItem.TimeText` is `h:mm:ss tt`
  and the Instance tab and Players panel stamps already used `h:mm tt` / `h:mm:ss tt`. New rows stay
  in that family; a `HH:mm:ss` value reads as a different feature beside them.
- **Tests: 1089.** `InstanceActivityTests` pins the log line shapes and their own times, instance
  scoping, the cap, a poll that finds nothing handing back the same list, the fold (150 identical
  Udon lines become one row with `x 150` and the last time), the filter, the empty box,
  `UpdateContextActivity` moving the rows with zero HTTP requests and emptying on a leave, the
  Instance tab taking its rows from its own log snapshot, the world dialog holding that same feed,
  and a real window drawing the rows and following the filter.

### What 1.0.141 changed

- **Context grew an "Instance activity" box, filtered, between the roster and today's sessions.**
  `ActivityFilters` (All / Joined / Left / Udon) drives `ContextViewModel.SelectedActivityFilter`,
  and `ActivityPage` (8 a page) holds the rows. The rows come from `VrChatLogPlayerService`, which
  now records `VrChatLogActivity` entries while it parses `OnPlayerJoined`, `OnPlayerLeft`, the
  client's own `[UdonBehaviour]`/`[UdonSharp]`/`[Udon]` lines, and `[Behaviour] Configuring Udon`,
  each stamped from the line's `yyyy.MM.dd HH:mm:ss`. Only the client's Udon lines are read - world
  `Debug.Log` output is not turned into activity. The list is capped at 100 (oldest dropped),
  cleared when the instance changes or the room is left, and published once per change
  (`_activitySnapshot` + `ActivityRevision`), so a poll that finds no new line hands back the same
  list.
- **Context follows Udon events on the poll it already runs.** `ObserveContextLogSnapshot` appends
  `snapshot.ActivityRevision` to the roster signature, so an Udon event that changes no player
  still refreshes the box within the existing 15 s history poll. There is no new timer, and the
  activity rides on `InstanceViewModel`'s own log read (`LogActivity`) instead of a second reader
  opening the same file. Do not give Context its own log timer.
- **Activity rows are cached by what they describe.** `ContextViewModel.RebuildActivity` reuses an
  `InstanceActivityItem` for an unchanged (kind, time, user, detail) event and only re-assigns the
  bound collection when the rows differ, so a refresh that finds the same events updates nothing.
- **The reply-window marker closes on the clock, not on the next feed read.**
  `MainViewModel.RefreshReplyWindowMarkers` runs from the header's existing one-minute `_clockTimer`
  tick (before the minimized check, so the state is right when the window is restored) and from
  every feed read. `MarkPastReplyWindow` raises nothing for a row that has not crossed. Invite
  requests use the same 15 minutes as invites; there is no separate window to add.
- **Tests: 1082.** `InstanceActivityTests` pins the four accepted log line shapes and their own
  timestamps, instance scoping, the 100-row cap, the unchanged-list / unmoved-revision second poll,
  and the filter; `AnInviteRequestKeepsTheSameFifteenMinuteReplyWindowAsAnInvite` and
  `TheReplyWindowMarkerClosesOnTheClockWithoutAnotherFeedRead` pin the invite-request window and
  the clock flip.

### What 1.0.140 changed

- **An invite's reply window is VRChat's documented 15 minutes, not a feed count.**
  1.0.139 marked rows by their position in the newest 40 of the feed, but that list was
  built from the feed itself, and VRChat stops returning an invite once it has been read -
  so a one-minute-old invite fell out of the list and showed `REPLY WINDOW CLOSED`. VRChat's
  2021.1.2p1 notes say "Invites now expire after 15 minutes"; `VrcApiClient.InviteReplyWindow`
  is that, and `MainViewModel.IsInsideReplyWindow` compares the notification's own timestamp.
  The row marker and a persisted row's marker on account load both use it; a row with no
  timestamp is left unmarked.
- **Decline with message is never refused before it is tried.** `OpenResponseComposer` no
  longer closes with an error for a marked row: the marker is a warning, the composer opens,
  and VRChat's answer (404 "Notification not found") is what reports an expired invite. Do not
  put the up-front refusal back; it blocked replies VRChat would have accepted.
- **Tests: 1075.** `DeclineWithMessageStillOpensForAnInvitePastVrChatsFifteenMinutes` pins a
  20-minute-old invite that is marked yet still opens the composer, and
  `AFreshInviteVrChatsFeedNoLongerReturnsIsNotMarkedClosed` pins the regression: a one-minute-old
  invite the feed stops returning after it is read stays unmarked.

### What 1.0.139 changed

- **An invite past VRChat's reply window is marked in the list.** `NotificationItem.IsPastReplyWindow`
  (with `ReplyWindowClosedHint`) is set from the same newest-40 window the composer checks:
  `MainViewModel.UpdateNotifications` marks every row after each feed read, and
  `LoadNotificationAccount` clears the flag for a newly loaded account until its feed answers.
  Only `CanDecline` rows (world invites and invite requests) can carry it. The row template shows a
  red `REPLY WINDOW CLOSED` chip under the sender line, and the detail pane shows the same chip
  above the action buttons, so the warning is visible before "Decline with message" is pressed.
  Marking removes the message only; plain Decline still removes the row. Do not hide the row or
  disable Decline - the row is still actionable locally.
- **Tests: 1074.** `InviteRowsPastTheReplyWindowAreMarkedInTheList` pins the marked/unmarked rows,
  and `AnInvitePastTheReplyWindowShowsItsMarkerInTheList` renders one expired and one fresh invite
  in the real window and finds exactly one visible marker.

### What 1.0.138 changed

- **Active instances read VRChat's full discover feed.** A world response's `slimInstances` is a
  short sample. `VrcApiClient.GetWorldInstancesAsync` reads
  `instances/discover?worldId=…&n=50&mode=active`, and `WorldDialogViewModel.CombineInstances`
  merges it with `World.SlimInstances` by instance id, with the discover head count winning and
  the world payload filling blanks (it can name a private instance the feed omits). `LoadAsync`
  reads both at once. `InstancesRefreshInterval` (30 s, `RefreshInstancesAsync`) re-reads the
  feed while the dialog is open; `ApplyInstanceListing` folds the answer into the existing rows:
  new instances join, `WorldInstanceItem.ApplySnapshot` moves counts in place, stale rows leave
  unless they are current, the focus row, the open Players row, or the row you are in, and
  `InstancesPage.SetSource` keeps the reader's page. Do not rebuild from `SlimInstances` on a
  tick - that is the shortlist and `RebuildInstances` also closes the player panel.
- **VRChat's reply window is the newest 40 notifications, not a duration.**
  `VrcApiClient.ReplyableNotificationWindow` is 40; `MainViewModel.UpdateNotifications`
  remembers the newest 40 legacy ids from each feed read, and `OpenResponseComposer` refuses an
  invite outside that window (`IsInsideReplyWindow`) with an explanation before a message is
  typed, removing the stale row. There is no fixed time: a busy account can push an invite out
  within minutes. `DeclineWithMessageRefusesAnInvitePastVrChatsNewestForty` pins a 3-hour-old
  invite behind 40 newer ones; `TestHooks.UpdateNotifications` feeds the window directly.
- **The remaining user-facing stamps are 12-hour.** Media `SessionDateText`/`SessionText`, the
  media library's Taken line, `ModerationLogRow.When`, and the continuity "Saved locally at" /
  "Imported" lines now use `h:mm tt`. `InstanceHistoryLogImporter`, `GroupPermissionDiagnostics`
  and file-name formats stay 24-hour on purpose; only change those if the reader sees them.
- **Tests: 1072.** `ActiveInstancesIncludeEveryInstanceTheDiscoverFeedLists` and
  `ActiveInstancesRefreshWhileTheDialogStaysOpen` cover the merge and refresh; the log-roster
  test now allows the discover request, which is not a per-instance read.

### What 1.0.137 changed

- **The Players panel's "Updated" stamp is 12-hour.** `WorldDialogViewModel.PlayersRefreshText`
  used `HH:mm:ss`; it now uses `h:mm:ss tt` so it shows `6:53:54 PM` instead of `18:53:54`. The
  other updated stamps already used `h:mm tt`; keep new ones in that family.
- **Tests: 1069.** The change is formatting only; the existing panel tests still cover the text
  being present.

### What 1.0.136 changed

- **The live world survives paging and tab switches.** `SyncCurrentWorldIntoPageOne` writes the
  resolved world into `_worldsPages[1]` (inserting its record when the popularity page never had
  it), and `LoadWorldsSectionAsync` refreshes the live world immediately after
  `EnsureWorldsLoadedAsync` on every visit. Without both, paging to 2 and back or leaving Worlds
  and returning republished a cache that lacked the world or its front slot. Page 1 is always
  sorted current-first by `PublishWorldsPage`.
- **The launch pill reports the live run, not the radio.** `RefreshRunningLaunchModeAsync` probes
  `LaunchService.GameRunningProbe` and `VrModeDetector.IsVrRunning` off the UI thread every 5 s
  (`RunningLaunchModeInterval`) and through a `SemaphoreSlim` so a refresh asked for after a
  launch cannot be dropped behind an older one. `HasRunningLaunchMode` hides the pill when
  VRChat is closed; the light is green for either mode and the label is the mode that is
  actually running. `VrModeDetector.VrRunningProbe`/`ClearCacheForTests` and
  `TestHooks.UseVrModeProbe` isolate the probe from a real SteamVR.
- **Tests: 1069.** `CurrentWorldStaysFirstThroughPagingAndTabSwitch` switches worlds after the
  page loaded, pages to 2 and back, then leaves and returns, asserting the new world is first and
  marked each time. The rejoin test now checks the pill against probes (radio changes do not move
  it; VR then Desktop do) and the real window draws the green light for Desktop.

### What 1.0.135 changed

- **The Worlds tab follows joins, switches and leaves on its own.** `SelectedSection` starts
  `StartWorldsLiveRefresh` on `worlds` and stops it anywhere else; the 5 s timer
  (`WorldsLiveRefreshInterval`) calls `RefreshWorldsLiveAsync`, which resolves the world from the
  game log while VRChat runs, marks it, moves its card to the front and inserts it when the
  current page never had it, then clears the mark on a leave. No search is repeated. The same
  path is what `RefreshWorldResultMarkers` uses when `InstanceViewModel.Instance` changes.
- **The log is authoritative while the game runs.** `ResolveCurrentWorldIdAsync` polls the log
  (off the UI thread, process probe included) and does not fall back to a possibly stale loaded
  instance; `_currentWorldResolved` makes the last answer (including "nobody") the one
  `KnownCurrentWorldId` reports. Do not make `Instance` win over a running game's log here, or a
  world switch/leave on the Worlds tab will be missed.
- **REJOIN WORLD targets where the account is now.** `RejoinWorldAsync` reads the live location
  first (`ResolveLiveLocationAsync`, fresh log while running, then the loaded instance, then the
  account location) and only falls back to `InstanceHistoryStore` when there is no current
  location. It updates on a world switch, so it cannot relaunch yesterday's instance. The
  running-game probe uses `LaunchService.GameRunningProbe` so tests can never close a real
  VRChat.
- **The launch bar says what was actually launched.** `MarkLaunchedMode` runs after a successful
  join (attached or fresh client) in `LaunchLocationAsync`, not when the Desktop/VR radio changes:
  `HasLastLaunchedMode`, `LastLaunchedModeLabel`, `IsLastLaunchDesktop`/`IsLastLaunchVr` feed a
  pill with a green Desktop light or a red VR light next to the LAUNCH AS row.
- **Tests: 1068.** `WorldCurrentInstanceTests` adds the Worlds tab's log-driven switch and leave
  (timer running, no search), and a rejoin that follows a switched instance, ignores a radio
  change until launched, and renders the green desktop light in a real window.

### What 1.0.134 changed

- **The current world no longer waits for the Instance page.** `WorldItem.IsCurrentWorld` used to
  come only from `InstanceViewModel.Instance`, which loads on the Instance page or an instance
  panel, so a fresh launch showed no YOU'RE HERE badge. `MainViewModel.ResolveCurrentWorldIdAsync`
  now falls back to `CurrentUser.Location`, then to the game log (`Task.Run` around process
  probing and `Poll`, like the other log readers), and `FetchWorldsPageAsync` prepends the
  current world's record to page 1 when VRChat's popularity page does not include it. Do not
  reintroduce an instance load just to mark the badge.
- **The current world is the first search result.** `PublishWorldsPage` marks from
  `KnownCurrentWorldId` and sorts `IsCurrentWorld` above favorites; `RefreshWorldResultMarkers`
  uses the same fallback so a late instance load still updates the badge. A failed
  `GetWorldAsync` for the current world is swallowed (the page still shows).
- **Tests: 1066.** The search-marker and window-badge cases in `WorldCurrentInstanceTests` were
  changed to start with no loaded instance and with the current world absent from the search
  response, then assert it is the first row and the only badge.

### What 1.0.133 changed

- **The world dialog's own current-instance timer.** "You are here" used to move only when the
  Players panel refreshed. `WorldDialogViewModel` now takes a `refreshLiveState` provider and
  runs `StartLiveRefresh` for the whole life of the dialog (15 s, `LiveStateRefreshInterval`),
  calling `InstanceViewModel.RefreshLiveStateAsync` and then `SyncCurrentInstanceRow`. Do not
  tie this to `ShowInstancePlayersAsync` or the panel timer: the label has to clear when the
  reader leaves with the panel closed, and `StopLiveRefresh` is called beside
  `StopPlayerRefresh` when the dialog is replaced or closed.
- **Leave detection uses the log while the game runs.** `RefreshLiveStateAsync` treats the game
  log as authoritative whenever `IsGameRunning`: no location in the log means the reader left,
  even if the API's user record has not caught up. VRChat is only asked when the instance
  actually changed (or to load it the first time); otherwise the log snapshot is applied.
- **World search marks the world you are in.** `WorldItem.IsCurrentWorld` comes from the live
  instance's `WorldId` in `PublishWorldsPage`/`RefreshWorldResultMarkers`, and the world card
  shows a green "YOU'RE HERE" badge. The marker is refreshed whenever `InstanceViewModel`
  raises `Instance`, so leaving clears the badge without re-running the search.
- **Tests: 1066.** `WorldCurrentInstanceTests` covers leaving with the Players panel closed
  (a real game log, the dialog's 100 ms test timer), the search marker on `Worlds`, and a real
  window showing exactly one YOU'RE HERE badge.

### What 1.0.132 changed

- **The Players panel polls the game log itself.** 1.0.131's log roster only moved while the
  Instance page was the open section, because `InstanceViewModel`'s log timer is gated by
  `SetActive`. `InstanceViewModel.RefreshRosterFromLogAsync` now polls and applies the roster on
  demand (loading the instance first if that page was never opened), and
  `MainViewModel.LiveInstanceRosterAsync` calls it from the dialog's 20 s refresh. Do not move
  this back behind `SetActive` or behind the Instance page's timer - that is what made names
  freeze when the dialog was opened from Worlds, Favorites or search.
- **The world dialog labels the instance you are in.** `MainViewModel.OpenWorld` passes
  `currentInstance: () => InstanceViewModel?.Instance`; `RebuildInstances` pins a matching row
  first with `WorldInstanceItem.IsCurrent` (green border, YOU ARE HERE chip) and adds the row
  from the live instance when VRChat's `slimInstances` omits it, which is the case that made a
  searched world look like it had no row for the reader. `SyncCurrentInstanceRow` runs with each
  panel refresh: a leave clears the label, removes the row it added and lets the panel say
  "You are no longer in this instance".
- **Active instances are paged.** `WorldDialogViewModel.Instances` stays the full list (tests
  use it); the panel binds `InstancesPage.Items`, a `PagedList<WorldInstanceItem>` of eight rows
  with the shared `ListPager`. Keep `InstancesPage.SetSource` in step with any change to
  `Instances` - `SyncCurrentInstanceRow` re-publishes it when the current row comes or goes.
- **Tests: 1063.** `WorldInstancePlayersTests` adds the shell's log poll while another page is
  open (with an appended join), the current-instance pin/leave path, paging 19 instances, and a
  real window with the YOU ARE HERE chip and a working pager. The roster tests read a temp game
  log through `VrChatLogPlayerService`, and the shell ones run on `WpfTestHost.RunAsync` because
  `InstanceViewModel` builds a `CollectionView`.

### What 1.0.131 changed

- **The Players panel refreshes itself while it is open.** `WorldDialogViewModel` starts a
  `DispatcherTimer` when the panel opens and calls `RefreshOpenPlayersAsync` every
  `PlayersRefreshInterval` (20 s, assert it stays >= 15 s in `WorldInstancePlayersTests`); a
  tick never overlaps a read (`_playersLoading`), a quiet refresh keeps the last good list when
  a read fails, and `StopPlayerRefresh` runs from the panel's Close button, `RebuildInstances`
  and `MainViewModel.CloseWorldDialog` (plus before a new dialog replaces the old one). Do not
  poll per row and do not leave the timer running after the dialog closes.
- **Your own instance is named from the game log.** VRChat returns `users` only for instances
  the account created (docs: `Instance.users` - "present on instances created by the requesting
  user"), so an arbitrary public instance can answer with a count and no names. `MainViewModel`
  passes `liveRoster: LiveInstanceRoster` into the dialog; it maps `InstanceViewModel.Players`
  (the log roster, already self-first) to `InstanceRosterPlayer` rows with the friend/self
  badges and friend avatars, and returns null for any other location so the panel falls back to
  the API. `PlayersFromLiveRoster`/`IsLiveInstance` mark that case.
- **When VRChat will not share a list, the panel says so.** `WorldInstanceItem.PlayersNote`
  explains it (it is not an error), while `PlayersError` is kept for a closed or unreachable
  instance. `ApplyLiveInstance` updates the row's count, capacity, region and type from each
  read, including `UserCountAlt` - `Occupants` prefers `userCount`, so setting only `n_users`
  left the row stale.
- **The header no longer repeats itself.** `SelectedInstance.DetailText` already ends in the
  occupancy, so the panel binds it alone instead of adding `OccupancyText` again; the player
  list is inside a 320 px `ScrollViewer`, and rows sort self, friends, then name.
- **Tests: 1059.** `WorldInstancePlayersTests` covers the quiet refresh (a join appears, a
  failed read keeps the list), the log roster path (no `/instances/` request at all), the
  "only shares" note with the live count, the timer starting and stopping, `LiveInstanceRoster`
  in the shell, and a real window where a quiet refresh draws a new name into the open panel.

### What 1.0.130 changed

- **The friend profile is no longer tied to the friend list's selection.** `SelectedFriend`'s
  setter used to load `null` into `SelectedFriendDetail` whenever the list cleared its
  selection, which happens on every page change, filter change and re-sort. It now keeps the
  open detail; `CloseFriendDetailCommand`, `ClearFriendSelection` and opening another profile
  are the only ways the popup closes. A page change or filter change can never close it.
  `FriendRefreshKeepsOpenProfilesTests.PagingAndFilteringTheFriendListKeepTheProfileOpen`
  opens a profile through the real ListBox, pages to the next page and changes the filter.
- **Active instances list their players.** Each `WorldInstanceItem` under "Active instances"
  has a **Players** button that reads the instance via `VrcApiClient.GetInstanceAsync` and shows
  capacity/occupancy plus `WorldInstancePlayerItem` rows (avatar, name, FRIEND chip). Each row's
  Profile button calls the same `MainViewModel.OpenUserProfile` the friend list uses, wired
  through `WorldDialogViewModel`'s `openUserProfile` constructor argument; Join passes the
  selected instance's location to `JoinWorldInstanceCommand`. The panel is inline in the
  Active instances card - do not turn it into a new `Panel.ZIndex` overlay without giving it a
  name and a branch in `EscapeOverlayAuditTests`. Player lists are loaded once per instance
  (`PlayersLoaded`), and a run with none or a failed lookup says so.
- **`Run` bindings in the instance panel are `Mode=OneWay`.** `Run.Text` defaults to TwoWay, so
  binding it to the read-only `DetailText`/`OccupancyText` faulted the load with
  "A TwoWay or OneWayToSource binding cannot work on the read-only property".
- **Tests: 1053.** `WorldInstancePlayersTests` covers the API-to-player mapping, the item's
  Players command, the failure/empty case, and a real window that clicks Players and finds the
  player's name, avatar and Profile button. Counts in earlier sections are per release.

### What 1.0.129 changed

- **A friend's own profile no longer closes on the friend poll.** The poll called
  `UpdateFriends` (which already refreshes the view) and then `RefreshFriendsView()` again;
  each refresh replaced `FriendsPage.Items`, the ListBox bound with
  `SelectedItem="{Binding SelectedFriend, Mode=TwoWay}"` dropped its selection, the setter
  cleared `SelectedFriendDetail` and the popup closed. The duplicate refresh is gone, and
  `RefreshFriendsView` now holds the open profile and restores its highlight around the
  republish, so a filter, search, re-sort, favorite toggle or friend action cannot close it.
- **`PagedList` does not republish an unchanged page.** `Publish` used to `Items.Clear()` and
  re-add on every `SetSource`, even when the visible page was identical, which cleared the
  bound selection of every paged list (friends, notifications, group lists, history). It now
  only touches `Items` when the page's items actually differ, and the page token still moves
  only on a real page change.
- **Tests: 1049.** `FriendRefreshKeepsOpenProfilesTests` runs the poll's snapshot merge in a
  real window with a friend's profile opened through the real ListBox (unchanged snapshot,
  then a presence change), a recent player's profile, and a friend-filter change; plus a
  `PagedList` case that republishing the same page raises no collection change.
- **What to watch:** do not refresh the friend view twice for one poll, and do not make a
  refresh clear `SelectedFriendDetail`. Those are the two ways this popup closed by itself.

### What 1.0.128 changed

- **A friend refresh no longer closes a profile that is not in the friend list.** Profiles for
  recent players, group members and history names live only in `SelectedFriendDetail`; the friend
  poll rebuilt the list and `RestoreSelection` looked the open profile up in `Friends`, found
  nothing and cleared it, so the popup vanished seconds after opening. `RestoreSelection` now keeps
  an open detail whatever the refresh found; it only clears the list selection whose row is gone.
  Do not make a refresh close `SelectedFriendDetail` - that is what users see as a popup closing
  by itself.
- **Group permissions are written to a diagnostic log.** `Services/GroupPermissionDiagnostics`
  appends each world-dialog snapshot to `%LOCALAPPDATA%\VrcCompanion\group-permissions.log`
  (scratch folder in tests): one block per group with the membership id, the permissions source
  (permissions endpoint, membership list, or not reported), the full permission list and
  `age gated create: YES/no`. `WorldDialogViewModel.LoadOwnersAsync` records it right after merging
  VRChat's permissions answer, including a failed lookup's message. It is deliberately not in the
  UI; delete the file any time. Keep it bounded (`MaxBytes`) and out of the normal drawing path.
- **Tests: 1045.** Two profile-refresh cases (a stranger's profile survives, a friend's profile and
  its row survive) and two diagnostic cases (per-group YES/no and a failed lookup).

### What 1.0.127 changed

- **A group's real role permissions come from the endpoint that owns them.** `GET
  users/{id}/groups` (the membership list) does not reliably carry `myMember.permissions`,
  so a moderator whose role may create age-gated instances was shown as a role with no
  rights and lost the 18+ checkbox. `VrcApiClient.GetMyGroupsAsync` now also reads
  `GET users/{id}/groups/permissions` and replaces each group's permission list with that
  answer (`ApplyMyGroupPermissionsAsync`); a failure leaves the list's own answer intact.
  This feeds everything that reads permissions - the create card's access types, the HOST
  list and the age gate - not just the checkbox.
- **`*` means every group permission.** `InstancePresentation.GroupInstanceAccess` and the
  age-gate check accept the wildcard, so an owner/admin role is not read as a role with none.
- **A role VRChat did not describe is left to VRChat.** If a group arrives with no
  `myMember` at all, the 18+ checkbox is offered rather than hidden, the same way the access
  types are; only a permission list that is present and lacks
  `group-instance-age-gated-create` hides it and shows the explanation.
- **Tests: 1041.** The dialog case adds a group whose list payload lacks the permission but
  whose permissions endpoint grants it, and keeps a group that truly lacks it.

### What 1.0.126 changed

- **The create card is checked through its bindings.** `WorldDialogCreateCardWindowTests` opens the
  real window and world dialog with two groups (one whose role has
  `group-instance-age-gated-create`, one without), then reads the realised controls: the 18+
  checkbox and its explanation are found by their content, the way back by
  `UsePersonalInstanceCommand`, and the access list by its `ItemsSource`. It asserts the checkbox
  is visible for the account and the permitted group, hidden with the explanation visible for the
  unpermitted group, and that the button restores the account's personal types and hides itself.
  A renamed property or a mistyped `Binding` path leaves those elements at their defaults, so the
  test fails instead of the card silently drawing the wrong host.
- **Tests: 1041.**

### What 1.0.125 changed

- **The age-gate checkbox follows the selected host's role.** It is always shown for the
  account; for a group it appears only when `group.MyMember.permissions` contains
  `group-instance-age-gated-create` (`InstanceOwnerOption.AgeGateAllowed`,
  `WorldDialogViewModel.HasAgeGateOption`). Otherwise the card shows `AgeGateUnavailableText`
  explaining that a group moderator can grant it, and switching hosts drops a tick that the new
  host cannot use (`AgeGate` refuses to turn on when `HasAgeGateOption` is false). A group whose
  `myMember` is missing counts as not allowed, because the permission is not actually known.
- **A group instance has a way back to a personal one.** Choosing a group scrolls the HOST list
  past "Just you", so the create card now offers `UsePersonalInstanceCommand` ("Make a personal
  instance instead") whenever a group hosts it; it selects the account again, restoring the
  personal access list and the "Create instance" button.
- **Tests: 1040.** Two cases pin the checkbox per host (account, permitted group, unpermitted
  group, and a stale tick) and the way back to a personal instance.

### What 1.0.124 changed

- **Every remaining popup list renders a real row in the suite.** `PopupRowRenderTests` opens the
  real window, puts one item into friend changes, recent players, notifications, group instances and
  saved accounts, and asserts the row's own button realised and is visible. These lists have no
  scoped-style use today, but an empty list never instantiates its template, so a future row edit
  that borrows a style from another overlay would still crash the window at runtime without them.
- **An instance can be age gated (18+) when it is created.** `WorldDialogViewModel.AgeGate` is a
  checkbox in the create card (under the instance types, above REGION) and is sent as `ageGate` on
  `POST /instances` for both personal and group instances. VRChat still decides: a group role needs
  `group-instance-age-gated-create`, and the API rejects the create if it does not.
- **Tests: 1038.**

### What 1.0.123 changed

- **The friend-locations row crashed the window with `XamlParseException`.** 1.0.122's new Details
  button used `ProfileGhostButton`, but that style is declared in the friend profile's
  `ScrollViewer.Resources` (line ~9664) and only exists inside that subtree; the row template threw
  `Cannot find resource named 'ProfileGhostButton'` the first time a friend row was measured. The
  button uses the window-level `GhostButton` now. Nothing else in 1.0.122 used a scoped style.
- **A row template is rendered by the suite.** `FriendLocationsRowTests` opens the real window with
  one friend-locations row and asserts the row's Details button exists and its command accepts the
  row's location. An empty popup never instantiates the template, which is why the crash got past
  `PopupEscapeTests`; do not test this popup with no rows.
- **Tests: 1032.**

### What 1.0.122 changed

- **A world opens on the instance it was asked about, not just the world.** `OpenWorld` takes an
  optional location and note, and `WorldDialogViewModel` pins that instance first in Active instances
  (`WorldInstanceItem.IsFocus`, `FocusInstance`). VRChat does not list a private invite among a
  world's visible instances, so the row is built from the location itself; when the instance is
  listed, the existing row is marked instead of duplicated. Every surface that names a world now
  passes its location: the profile popup's World details button and its world row, the friend
  locations rows, an invite's Open world details, and the Friends tab's friend command. The new
  `MainViewModel.OpenWorldDetailsForLocationCommand` is the shared entry point (empty or
  `private` locations fail its CanExecute).
- **The popup profile shows the world, not just a line of text.** `FriendDetailViewModel` reads the
  world it points at and exposes its picture (`WorldImageUrl`), drawn at 64x40 beside the world line;
  `HasWorldId` reveals an Open world details link in the same card.
- **Group instances can be created from the world dialog.** The HOST list offers the account ("Just
  you") and each joined group whose role carries an instance-creation permission
  (`InstancePresentation.GroupInstanceAccess` maps `group-instance-public-create`/`-open-create`,
  `-plus-create` and `-restricted-create`/`-members-create`; a group without `myMember` is left open
  for VRChat to judge). Choosing a group swaps ACCESS to Group public / Group+ / Group members and
  defaults to the most limited kind the role allows. `VrcApiClient.CreateInstanceAsync` gained
  optional `ownerId` and `groupAccessType`, sending `type: "group"`, the `grp_…` id as owner, and
  `groupAccessType` with `canRequestInvite: false`.
- **The world dialog is never opened underneath the popup that asked for it.** The friend profile
  (z 30/34) and friend locations (23) sit above it (20), so `OpenWorld` closes a selected friend
  profile and the friend-locations list before showing the dialog.
- **Tests: 1031.** `WorldDialogInstanceTargetTests` pins the pinned invite row, no duplicate of a
  listed instance, permission-filtered owners, the group create payload, the personal owner, the
  profile-location command, the popup closing, the inline create error, and that non-world
  locations are not offered.

### What 1.0.121 changed

- **The sidebar account card shows your picture too.** The card under the nav (and in the
  open-VRChat footer) still drew the letter `AvatarInitial` on every page, because it binds the shell,
  not the Accounts view model. It now overlays `controls:AsyncImage` on the letter like the account
  rows do, bound to the new `MainViewModel.ProfileImageUrl`, which picks the same avatar URL the
  profile page decodes (`PickAvatarThumbnailUrl`, 68 px for the 34 px circle). The letter stays
  underneath as the fallback. `CurrentUser`'s setter raises `ProfileImageUrl`, so a sign-in or an
  account switch replaces the letter without a restart.
- **Every current-user avatar site is covered now:** the sidebar card, the Accounts header, both
  saved-account lists and the Context page's account card.
- **Tests: 1022.** `SavedAccountSignInTests.TheSidebarAccountCardShowsTheSignedInPicture` reads a real
  window, finds the sidebar card by its `OpenOwnProfileCommand` and asserts the visible picture is
  the signed-in user's URL.

### What 1.0.120 changed

- **Every account row shows that account's VRChat profile picture.** The signed-in header on the
  Accounts page and both saved-account lists (Accounts page and sign-in screen) draw the account's
  avatar with `controls:AsyncImage` on top of the letter initial, which stays underneath as the
  fallback for a row whose picture is not known yet.
- **The picture is saved with the session.** Each `<accountId>.json` now has an `imageUrl` beside the
  display name. `MultiAccountService.RegisterAccount` takes it from the user record on sign-in and
  on an account switch and never overwrites a stored picture with a blank one;
  `SetAccountImageUrl` fills in accounts saved by an older build.
- **Legacy rows get their picture without using their cookies.** `MultiAccountViewModel.RefreshAccounts`
  takes the signed-in row's picture straight from the live user record and looks the remaining rows
  up read-only through the current session (`GetUserAsync`), so no stored account cookie is ever
  used or rotated for this. Until that lookup answers, the row keeps its letter.
- **Tests: 1021.** `SavedAccountSignInTests` pins that a picture survives a restart, that re-saving a
  session without artwork keeps the stored one, that the live signed-in user fills a row saved
  before pictures existed, and—in a real window—that the Accounts header, both saved rows and the
  sign-in list each render an `AsyncImage` carrying the right URL.

### What 1.0.119 changed

- **A popup no longer closes on the click that opened it.** Every window popup draws a backdrop over
  the whole window, so the backdrop appears under the pointer in the middle of the gesture that
  opened the popup. The press that finishes that gesture - the second press of a double-click, or a
  mouse button that chatters - then landed on the brand-new backdrop and closed the popup before it
  could be read. `Controls/OverlayBackdropGuard` marks a protected backdrop when it becomes visible
  and swallows a left press for its first `GuardMilliseconds` (400 ms), so only a later, deliberate
  click closes the popup. Escape and each popup's X button are untouched.
- **Every backdrop is protected.** The 20 backdrop buttons in `MainWindow.xaml` and Continuity's
  session sheet in `Controls/ContinuityView.xaml` carry
  `controls:OverlayBackdropGuard.Protect="True"`. The guard is code-only: nothing else about an
  overlay changed.
- **Tests: 1018.** `OverlayBackdropGuardTests` pins that a fresh backdrop swallows the opening
  press, that a click after the guard still closes, that a real window's profile backdrop behaves
  the same way, and a source audit that fails when a new `Cursor="Arrow"` backdrop lacks the guard.

### What 1.0.118 changed

- **The sign-in screen lists the accounts saved on this PC.** A `SAVED ACCOUNTS` block sits above the
  username box, one compact row per stored account with its display name and a `Sign in` button, and
  it hides itself when nothing is saved. Each button runs `MultiAccountViewModel.SwitchAccountCommand`
  - the same command the Accounts page uses - so it checks the stored cookie with `/auth/user` and
  signs in through the existing `SessionSwitched` path. The block is a `ScrollViewer` capped at
  150 px so a long list cannot push the password fields out of the card.
- **The Accounts page has a way back to it.** `Back to sign-in` in the signed-in card runs
  `MainViewModel.ReturnToSignInCommand`. It re-saves the live cookie when `RememberSession` is on
  (VRChat rotates it), then `VrcApiClient.ParkSession` drops the in-memory cookie and user and
  `SignOutLocally` puts the window back on the sign-in screen. `ParkSession` deliberately does not
  call `auth/logout`, so every saved cookie stays valid and clicking the account signs straight back
  in. `MultiAccountViewModel.Refresh` repopulates the list for the login screen.
- **Sign out is unchanged and still ends the session.** `LogoutAsync` calls VRChat and invalidates
  the cookie; only the parked path keeps sessions usable. A signed-out account whose cookie VRChat
  has expired reports `That saved session has expired. Sign in with that account again to refresh it.`
- **Tests: 1014.** `SavedAccountSignInTests` proves the account list and its encrypted cookies come
  back from a second `MultiAccountService` instance, that `ReturnToSignIn` leaves `IsLoggedIn` false
  while both cookies are still readable, and - in a real window - that the Accounts page's button
  reaches the sign-in screen, which shows one row per saved account with each button wired to
  `SwitchAccountCommand`. `MultiAccountService` gained an internal constructor that takes a folder,
  so the tests never read the real `%LOCALAPPDATA%\VrcCompanion\accounts`.

### What 1.0.117 changed

- **The member-since card is pinned by a real window.** `MemberSinceCardWindowTests` builds the
  real `MainWindow`, opens the profile overlay and reads the live visual tree: it asserts the card
  is visible with the month when `date_joined` parses, collapsed without it, and revealed on an
  open stranger's card once `ApplyUser` delivers the record. A renamed binding path or a dropped
  `OnPropertyChanged` fails the suite. The card is found by its `ON VRCHAT SINCE` label inside the
  `FriendProfileOverlay` subtree - the dashboard has a second card with the same label - and the
  test walks up to the card `Border` because the label's ancestors are two `StackPanel`s first.
- **Tests: 1011.** The three window cases above join the four view-model cases in
  `FriendProfileMemberSinceTests`.

### What 1.0.116 changed

- **The profile popup says when the account joined VRChat.** A card between the bio links
  and the groups reads `Member since Mar 2023`, with the exact day as its tooltip. It comes from
  `VrcUser.date_joined`, which every user record carries - the friend list for friends, the
  `/users/{id}` record `LoadLiveUserAsync` fetches for strangers opened through
  `OpenUserProfile`, and the signed-in account itself. `/profile` has no join date, so do not
  try to read it there. `FriendDetailViewModel.MemberSince`/`MemberSinceText` parse with
  `DateTimeOffset` and the month is formatted in the current culture.
- **The card hides itself when there is no usable date.** A missing or unparseable
  `date_joined` leaves `HasMemberSince` false, so the popup looks exactly as it did before
  rather than showing an empty row.
- **Tests: 1008.** `FriendProfileMemberSinceTests` covers a friend's record, a stranger's
  record arriving through `ApplyUser` after the stub, a missing date and a bad date.

### What 1.0.115 changed

- **The Instance page answers Escape.** It is a popup section (`_instanceNav` is not in `Sections`) with
  a Close button bound to `CloseInstanceCommand`, but the chain had no branch for it, so the key fell
  through to the window behind. The branch is last, after the friend popups and before browser focus,
  because a profile or world dialog opened from the roster sits on top; Escape leaves the page exactly
  as its Close button does, returning to the section it was opened from.
- **Tests: 1004.** `EscapeClosesTheInstancePage` and `EscapeClosesTheProfileBeforeTheInstancePage` open
  the real page in a window; the second presses Escape twice, closing the profile and then the page.

### What 1.0.114 changed

- **The Escape audit is now enforced by the suite.** `EscapeOverlayAuditTests` scans `MainWindow.xaml`
  and `Controls/ContinuityView.xaml` for every element with a `Panel.ZIndex` and reads the chain back out
  of `MainWindow.xaml.cs` (`OnPreviewKeyDown` plus the two helpers it calls). It fails when a stacked
  element has no `x:Name`, when a named one has no entry in the test's branch table, when the flag or
  command its branch mentions is gone, or when a helper that owns branches is no longer called. The
  branch table is the one place a new overlay is registered, so adding a popup without a branch is a red
  suite rather than the next audit.
- **The five unnamed stacked overlays are named.** `FriendProfileOverlay`, `LaunchChooserOverlay`,
  `InviteComposerOverlay`, `ResponseComposerOverlay` and `WorldDialogOverlay` had only `Panel.ZIndex`, so
  the scan could not see them; all 21 stacked layers (20 in `MainWindow.xaml`, 1 in the Continuity view)
  are covered now.
- **Tests: 1002.** The real files audit clean, and two synthetic cases prove the guard fails for a new
  overlay with no branch (while leaving a correct one alone) and for a branch whose command was removed.

### What 1.0.113 changed

- **The last Escape gaps are closed.** Five page-local layers were still outside the chain: the media
  picture viewer (10, `CloseViewerCommand`), the moderation member card (6,
  `CloseMemberCardCommand`), and Continuity's session sheet (a modal with a backdrop inside its page,
  `CloseSessionCommand`), people detail (`ClosePersonCommand`) and worlds detail
  (`CloseWorldCommand`). They close after the window popups, because one page is shown at a time and
  none of them can sit under a window overlay.
- **Context has no popup of its own.** Its rows open a profile (the friend-profile branch) or a
  Continuity layer (the branches above), so it inherited the same gap and is covered by them rather
  than by a branch of its own. Do not add a Context branch for a layer that does not exist.
- **The overlays are named.** `MediaViewerOverlay`, `ModerationMemberCardOverlay`,
  `ContinuitySessionOverlay`, `ContinuityPersonDetail` and `ContinuityWorldDetail` are `x:Name`s for
  the tests. The media and groups pages have to be the shown section before their overlays are in
  the tree; the Continuity view is a `UserControl`, so its names live in `Controls/ContinuityView.xaml`.
- **Tests: 999.** Five new cases: the picture viewer (a generated PNG through the Media page), the
  member card (through `ShowMemberCardForTests`, the same flag a row click sets) and the three
  Continuity layers.

### What 1.0.112 changed

- **Every window overlay answers Escape, in z-order.** An audit of all 19 `Panel.ZIndex` overlays in
  `MainWindow.xaml` found eight without a branch and one pair in the wrong order. Added branches for
  the update prompt (400, `CloseCommand`), advanced launch (62, `CancelAdvancedLaunchCommand`),
  favorite slot picker (50, `CancelFavoriteSlotCommand`), group info (`ProfileZIndex + 1`,
  `CloseGroupInfoCommand`), the profile's group list (`ProfileZIndex + 1`, `CloseGroupsCommand`), the
  boop preview (20, `CloseBoopPreviewCommand`) and the world dialog's siblings; the media viewer
  (10) and the moderation member card (6) stay outside the chain because they live inside their
  pages.
- **The profile and instance history now compare z-indexes.** The profile is 30 normally and 34 when
  a history row opened it; the history popup is 32. The chain used to check the profile first, which
  closed the profile underneath when `OpenInstanceHistoryFor` had opened the list over it. It now
  reads `ProfileZIndex` (constant `InstanceHistoryOverlayZIndex = 32`) and closes the higher layer
  first.
- **The overlays are named.** `BoopPreviewOverlay`, `ProfileGroupsOverlay`, `GroupInfoOverlay`,
  `FavoriteSlotPickerOverlay`, `AdvancedLaunchOverlay` and `UpdateOverlay` are `x:Name`s now, so the
  tests find them in a real window.
- **Tests: 994.** Seven new cases in `PopupEscapeTests`, three of them pairs: the slot picker before
  avatar details, the profile's group list before the profile, and history before the profile that
  opened it. `UpdateViewModel.ShowForTests` and `GroupViewModel.OpenGroupInfoForTests` are the seams
  for the two popups whose real open path needs an update check or a group request.

### What 1.0.111 changed

- **Escape steps out of a session detail before it closes the history popup.** 1.0.110's
  `IsOpen` branch closed everything, so reading a session and pressing Escape lost the list. The detail
  is its own layer (`Panel.ZIndex="33"` over the list's `32`), so `IsDetailVisible` is now checked
  first and runs the list's `BackCommand`; the `IsOpen` branch then closes the popup on the next
  press. `InstanceHistoryDetailOverlay` is the detail grid's `x:Name` for the test.
- **Tests: 987.** `EscapeLeavesTheSessionDetailBeforeItClosesInstanceHistory` opens a real row from a
  temp store, presses Escape once (detail collapsed, popup open, no selected session) and again (popup
  closed).

### What 1.0.110 changed

- **Escape closes instance history and avatar details.** Both are full-window popups but neither was in
  `OnPreviewKeyDown`'s chain. Avatar details (`Panel.ZIndex="40"`) now closes through
  `CloseAvatarDetailsCommand` before the launch chooser and the friend detail, and instance history
  (`32`) closes through `InstanceHistoryViewModel.CloseCommand` after the friend detail (a profile
  opened from one of its rows sits at `34`, above it) and before the friend popups.
- **Both overlays are named.** `AvatarDetailsOverlay` and `InstanceHistoryOverlay` are the root grids'
  `x:Name`s, so `PopupEscapeTests` finds them in a real window and checks them collapsed.
- **Tests: 986.** `PopupEscapeTests` covers all five popups, and `OnePressClosesThePopupOnTopOnly`
  opens all five and closes them one press at a time in z-order: avatar details (40), instance history
  (32), recent players (25), friend changes (24), friend locations (23). Escape closes history as a
  whole, so an open session detail goes with it - the list's Back button still steps back to the list.

### What 1.0.109 changed

- **Escape closes the friend changes popup too.** 1.0.108 added friend locations and recent players to
  the chain, but friend changes (`Panel.ZIndex="24"`) sits between them in the same family and was
  still missing, so the key left it open and the window behind it answered. `IsFriendChangesOpen`
  now closes through `CloseFriendChangesCommand`, between recent players (25) and friend locations
  (23), and marks the event handled. One press closes the popup on top, the next the one under it.
- **The overlay is named.** `FriendChangesOverlay` is the root grid's `x:Name`, so `PopupEscapeTests`
  finds it in a real window and checks it collapsed after the press.
- **Tests: 984.** `EscapeClosesTheFriendChangesPopup` joins the two other popup tests, and
  `OnePressClosesThePopupOnTopOnly` now opens all three and closes them in z-order, one press each.

### What 1.0.108 changed

- **Escape closes the friend locations and recent players popups.** Both fill the window with a dim
  backdrop and a Close button, but `MainWindow.OnPreviewKeyDown` had no branch for either, so the key
  left them open and the window behind them still answered it. Their branches now sit after the
  friend detail and before browser focus, in z-order: recent players (`Panel.ZIndex="25"`) close
  through `CloseRecentPlayersCommand`, friend locations (`23`) through `CloseFriendLocationsCommand`,
  and each marks the event handled. One press closes the popup on top, the next closes the other.
- **The two overlays are named.** `FriendLocationsOverlay` and `RecentPlayersOverlay` are `x:Name`s on
  their root grids, so `PopupEscapeTests` can find them by name in a real window and check the
  collapsed state after the press.
- **Tests: 983.** `PopupEscapeTests` pins both popups and `OnePressClosesThePopupOnTopOnly` pins the
  order. `TestHooks.AttachRecentPlayersViewModel` attaches that view model the way
  `AttachInstanceHistoryViewModel` attaches history, because the shell builds it only inside
  `InitializeAsync` and the suite skips startup restore.

### What 1.0.107 changed

- **Escape closes the sign-out card and never signs out.** `OnPreviewKeyDown` already answered Escape
  for the composers, the world dialog, the friend detail and browser focus, but not for the card
  1.0.106 added, so the press fell through to the window behind it. The `IsLogoutConfirmationOpen`
  branch is now first in the chain (the card is the topmost overlay); it runs `CancelLogoutCommand`
  and marks the event handled. `EscapeCancelsTheConfirmationAndNeverSignsOut` raises a preview
  `Key.Escape` on a real window and pins the handled flag, the collapsed card and `IsLoggedIn`.

### What 1.0.106 changed

- **Sign out asks first.** `LogoutCommand` used to sign out on the click, and it sits beside Refresh in
  the top bar and inside the Settings account card. It now only opens `IsLogoutConfirmationOpen`,
  which shows a bordered card over the window; `ConfirmLogoutCommand` is the one path to
  `LogoutAsync` and `CancelLogoutCommand`/the backdrop close it. `SignOutLocally` closes the card too,
  so a session that expires while it is open does not leave it up. The expiry and two-factor-cancel
  paths still sign out (or cancel) without asking, because there is no signed-in session to protect.
- **The overlay is `Panel.ZIndex="30"`**, above the friend-locations (23) and recent-players (25)
  popups, so it cannot be clicked through. `SignOutConfirmationTests` pins the commands and finds
  `SignOutConfirmationOverlay` in a real window, hidden before and visible after.

### What 1.0.105 changed

- **Every switch settles.** 1.0.104 released memory only when a page was given up - leaving Media or the avatar library, or pushing a page out of the two-view cache. Two light tabs both stay cached, so Worlds -> Friends evicted nothing and settled nothing. `ShowSelectedSection` now schedules the settle on any real switch (selecting the open section again is not one; startup is not one), still coalesced into one collection a second after the last hop.
- **The quiet-heap cost is 10-12 ms** (three runs in the probe), against 21 ms and 267 MB handed back for the 256 MB-of-garbage probe. `MainWindow.SettleCount` exists for `SwitchingBetweenTwoLightSectionsStillSettles` and `ReturningToTheSectionThatIsAlreadyOpenDoesNotSettle`.
- **A light tab still keeps its rows for the 90 s grace**; what the settle returns there is its garbage and the decode cache, not its data. Only Media and the avatar library release data on leave.

### What 1.0.104 changed

- **A tab switch gives the memory back.** `MainWindow.ScheduleSettle` used to send `GC.Collect(2, GCCollectionMode.Optimized, blocking: false)`, a hint the GC may ignore, and skipped any switch within 20 s of the last one. The log showed Media at `683 -> 1095 -> 1178 MB` working set and `1178 MB` still there after switching to Worlds. `Services/MemorySettle` now drops the decoded-image cache, collects with `GCCollectionMode.Aggressive`/`Compacting` plus `LargeObjectHeapCompactionMode.CompactOnce`, waits for finalizers and collects again, then logs `memory: settled in Xms freed=YMB`. Every switch that hands a page back schedules one (coalesced, one second after the switch); 1.0.105 extended that to every switch.
- **Aggressive is the mode that matters.** Probe with the metadata pass's buffer pattern (256 MB of dropped 256 KB/512 KB buffers, 48 MB library live): peak 339 MB private -> old hint 340 MB (0 freed) -> forced collect only 327 MB (12 freed, managed 310 -> 55 MB but 307 MB still committed) -> `MemorySettle` 72 MB (267 MB freed, 55 MB committed), 21 ms for both passes. A plain forced `GC.Collect` reclaims the heap but leaves the segments committed, which is exactly the reported "it stays where it is".
- **Media is released on leave, not after a grace period.** `MediaDataGrace` is zero like avatars. `MediaLibraryViewModel.ReleaseData` now returns bool, closes the viewer, cancels the metadata pass and drops `_allItems`, `_itemsByFolder`, `_photoCache`, the 48 reusable `PageCards` (through `RebuildPage`) and the filter rows; it refuses (false) while a scan runs, so `MainWindow` retries via the renamed `SectionReleaseRetryDelay`. `DataGraceFor` in `MainWindow` decides which sections are released immediately.
- **`MediaThumbnailRenderTests` no longer pins the `BitmapImage` instance** after a hidden page is shown again - the settle drops the shared decode cache, so a card may decode again; the render check still asserts the same picture draws.

### What 1.0.103 changed

- **No image decodes wider than twice the box it draws in.** `ImageDecodeBudgetTests` parses every `AsyncImage` in every `.xaml`, takes the nearest ancestor that names a numeric `Width`, and fails when `DecodeWidth` is above twice it (96 px floor for the tiny avatars). Twelve sites were over: the enlarged boop card decoded 640 px into a 160 px box (921,600 B -> 230,400 B for a 1080p source), the group card 256 into 64 (262,144 -> 65,536), the notification chips 220 into 52 (193,600 -> 43,264, twice), the invite world 360 into 92 (292,320 -> 76,544), the media viewer's world chip 240 into 76 (157,440 -> 63,232), the avatar detail 300 into 122 (360,000 -> 238,144), the avatar grid 256 into 112, and four avatar chips 128/112 into 52-56. About 1.5 MB less decoded pixel data for one screen holding one of each, and the same 24 MB loader cache now holds roughly four times as many of them.
- **`MediaItem.Thumbnail` is gone.** Nothing called it; the grid decodes through `AsyncImage` at 160 px, so the per-item cache only kept a second, 320 px decode of every file the library holds for the session. `LoadBitmap` stays, because the viewer uses it.
- **Decode the size you draw at 200% scaling.** `DecodePixelWidth` is physical pixels: a 52 DIP box is 104 px on a 200% display, so twice the box is the last useful width. Do not "improve" a small box back to a round 256 - it costs bytes and buys nothing on screen.

### What 1.0.102 changed

- **A media card decodes at the size it draws.** `ImageLoader.LoadAsync(path, 160)` was measured returning a 1920x1080 frame (8,294,400 B) instead of 160x90 (57,600 B): forty-eight cards held about 398 MB of pixels, which is the gigabyte the Media tab reached on a real library. Two bugs stacked. `TryDecodeWpf` set `BitmapCreateOptions.IgnoreImageCache`, and WPF's `ImagingCache` is keyed by URI - a `StreamSource` has none, so `EndInit` threw `ArgumentNullException` and every decode fell back to Skia. Then `DecodeSkiaScaled` accepted the size `SKCodec.GetScaledDimensions` offered, and PNG (VRChat's format) answers with the source size, so it decoded ten megapixels and reported success; the resize fallback never ran.
- **Neither fix alone is enough.** Without `IgnoreImageCache` WPF decodes PNG/JPEG at `DecodePixelWidth` again; `DecodeSkiaScaled` now returns null when the codec's answer is the source width, so `DecodeSkiaFullSize` resizes WebP-class formats that cannot scale, and JPEG still uses its whole-factor scale. `AScreenshotIsNotDecodedAtItsSourceResolution` and `ALocalScreenshotLoadsAtTheWidthTheMediaGridAsksFor` pin both halves through the path the grid uses.
- **The open history row is the newest-starting group the log never saw you leave.** After 1.0.101 grouped by `(account, location)`, "open" was still decided by position, so an import recorded after the live session took it, and the live row came back with a leave time it never had. `BuildEntries` now prefers a group with no self leave and, among those, the newest start; a leave-less row older than another leave-less row stays closed, so a crash's missing leave does not keep growing forever. `AnImportedSessionRecordedAfterTheLiveOneDoesNotFinishIt` and `OnlyTheNewestLeaveLessSessionStaysOpen` pin both cases.
- **Media model data is not the problem.** 4,000 pictures with 400 sessions of 25 players retain 1.4 MB; do not move work off the model to chase a memory report before checking the decoded pixels.

### What 1.0.101 changed

- **A session is grouped by account and location, not by "the previous row".** Rows are read in timestamp order (`ORDER BY created_at_ts, id`), but a row recorded later can carry an older timestamp - an import, a replay, two writes a minute apart. Landing between a session's join and its leave, it used to end the run, so the session's leave started a second row at the same location (a leave-only row whose start and end are the same moment). With 500 stored sessions plus one such row, the store returned 502 rows with two repeated locations and the popup showed 498. `GroupAll`/`AppendGroups` now keep the open `GroupState` per `(account, location)` in `EventRowCache.OpenGroups` and hand a row to its own session wherever it sorted; `AddRowInTimeOrder` keeps a group's rows in timestamp order because `BuildEntry` reads `Rows[0]` and `Rows[^1]`.
- **The cap was not the cause.** `MaximumEntries = 500` takes the newest groups in reverse order and never splits one. Do not "fix" a short list by raising it.
- **`ALateRowStampedInsideASessionDoesNotSplitIt`** pins the two-row result and each row's real times. `ViewModelCollapsesRepeatedVisitsToTheSameInstanceButKeepsOtherInstances` used to expect three source sessions for two visits; that expectation was the bug written down, and it is two now.
- **Do not go back to grouping by `groups[^1]`.** The 1-hour tolerance and the self-left rule stay in `StartsNewGroup`; only *which* group a row is offered to changed.

### What 1.0.100 changed

- **A history refresh reuses the rows that did not change.** 1.0.98 made a poll with no new events free, but the first poll after any change still rebuilt all 500 `InstanceHistoryItem`s. `RefreshAsync` now keeps the shown item per location and reuses it when `SameFinishedEntry(shown.Entry, entry)` says the merged entry is the same: world name/thumbnail/creator/owner, join/leave times, `IsPhotoSnapshot`, the source session ids and every player's key, display name, avatar and visits. Measured with 200 finished sessions plus one live join: 1,354,840 B per refresh with reuse disabled, 159,640 B with it.
- **The open row is never reused.** Its `LastSeenAt`, duration and its players' open visits move every poll, so `SameFinishedEntry` returns false for a row with `LeftAt is null`; that one row is still rebuilt. Add a field to the comparison only after checking the row actually displays it - a missing field freezes it.
- **The collection is only republished when the item sequence changes** (`SameItems`), so a poll that reuses everything leaves the `ObservableCollection` alone. A single changed row still replaces the collection, which rebuilds the realised containers; the row objects are kept.
- **`ARenamedHistoryRowIsRebuiltAndTheRestAreReused`** pins both halves: a metadata rename produces a new item with the new name, and the other location keeps the same object. Do not reuse `InstanceHistoryItem`s across a metadata change to save the allocation; the row would keep the old name.

### What 1.0.99 changed

- **The activity feed skips an unchanged friend list.** `ApplyFriends` runs on every presence refresh with the complete list. It now computes `FriendSignature.Compute(friends)` and returns after updating `_previousFriends`, unless a bio change was observed - the same rule the online poll (`MainViewModel`/`ApplyOnlineFriends`) already used. Measured with 2,000 friends: 1,445,328 B per unchanged poll before, 81,736 B after. What is left is `FindProfileAvatarChanges` and `ObserveFriendBios`, which must still see every snapshot.
- **The feed fingerprint covers the avatar id.** It hashes id, display name, username, location, status, status description, `CurrentAvatar` and `CurrentAvatarImageUrl`. Dropping `CurrentAvatar` makes the avatar-change rows disappear (the two existing avatar tests caught exactly that); dropping the display name freezes a rename in old rows. `FindProfileAvatarChanges` fills its previous-lookup dictionary in a loop instead of `GroupBy().ToDictionary()`.
- **The notification store does not rewrite an unchanged file.** `PersistNotifications` saves on every notification refresh. `NotificationPersistenceStore.Save` now hashes the account's JSON through a hashing `IBufferWriter` (FNV-1a, no document string) and returns when it matches the last write for that account. Measured with 300 boops + 400 cleared ids: 1,502,080 B and a 110 KB rewrite per unchanged save, 80,848 B and no write after. A changed account writes the whole file through `AtomicFile.WriteJson`, so the file is compact (110 KB -> 65 KB there). `_lastSavedAccounts` is dropped on a failed save so a cache entry can never mask a write.
- **World search rows were measured and left alone**: 24 `WorldItem`s cost 1,536 B, because the strings are computed on bind and the page owns no commands.

### What 1.0.98 changed

- **A history poll with no new events keeps its rows.** `InstanceHistoryStore.Revision` counts every write (add, merge, delete, delete-many, metadata, player events, id repair). `InstanceHistoryViewModel.RefreshAsync` returns early when the revision is unchanged and rows exist, so it no longer rebuilds 500 `InstanceHistoryItem`s (players, timeline, seven commands each) for nothing. Measured with 500 sessions: 3,224,536 B per idle poll before, 40 B after. `InstanceHistoryItem.RefreshOpenDuration` keeps the running session's time honest when the rebuild is skipped.
- **`Close()` releases the built rows** and resets `_lastRevision`, so reopening rebuilds from SQLite. About 1.9 MB freed for a 500-session history. Any code that reads `Entries` after closing must refresh first.
- **A real change still rebuilds**: a write bumps the revision and the next poll rebuilds (11.1 MB for 500 sessions, only when something changed). Do not make the store's reads bump the revision, or the skip never fires; do not drop `BumpRevision` from a write path, or that change never reaches the list.

### What 1.0.97 changed

- **A bulk clear confirms before it removes anything.** `ClearAllNotifications`/`ClearFilteredNotifications` now only open `IsClearConfirmationOpen` with a `ClearConfirmationText` naming the count; `ConfirmClearConfirmationCommand` runs `PerformClearAllNotifications`/`PerformClearFilteredNotifications`, `CancelClearConfirmationCommand` closes the panel. A single row's Clear stays one click. Changing the filter closes the panel, because a pending "this filter" clear belongs to the filter it was opened on.
- **The filter commands follow the selected filter.** `UpdateNotificationFilterState` raises `ClearFilteredNotificationsCommand` and `MarkFilteredNotificationsReadCommand`, so picking a filter re-evaluates its buttons instead of leaving them disabled until the next clear.

### Do not undo these

1. **No `DropShadowEffect`.** If a panel now reads as too flat, give it a baked edge - a second
   `Border` or a thicker `BorderBrush` - rather than restoring the blur.
2. **Lite mode stays one switch.** `AppPerformance.LiteMode` is the single truth, persisted as
   `CompanionSettings.LiteMode` (`bool?`, null means auto-detect from `RenderCapability.Tier` below
   tier 2) and applied through `AppPerformance.Apply`/`Set`. `Set` raises `Changed` on the calling
   thread; `MainWindow.OnPerformanceChanged` marshals to the dispatcher and evicts pages down to the
   new `MaxCachedSectionViews`, and `MainViewModel.ApplyPerformanceProfile` restarts the activity
   timer with the new interval. Do not add a second "low spec" flag: two switches will disagree and
   the one nobody wired is the one a user turns on.
3. **Every new decode path clamps.** Call `ImageLoader.ClampDecodeWidth` before decoding, or lite
   mode's biggest memory win is lost for that call site. `AppPerformanceTests` pins the clamp.
4. **Log, file and network reads stay off the UI thread.** Follow the 1.0.83 shape: `Task.Run` the
   blocking part, a bool to stop overlap, re-check the account after the await, apply on the
   dispatcher. A job that runs on the UI thread and can exceed `UiJobTrace.SlowJobMilliseconds`
   (200 ms) belongs in `UiJobTrace.Shared.Begin("name")`, so a freeze names it.
5. **Do not re-add `EmptyWorkingSet` or `SetProcessWorkingSetSize`.** They shrink the reported
   working set and slow the app down. Memory is given back by `MemorySettle.Run` on a section
   switch: drop the decoded-image cache, then `GC.Collect(GC.MaxGeneration,
   GCCollectionMode.Aggressive, blocking: true, compacting: true)` with
   `LargeObjectHeapCompactionMode.CompactOnce`, `WaitForPendingFinalizers`, and one more pass. Do
   not put it back on a hint (`Optimized`, `blocking: false`) or on a plain `Forced` pass: the hint
   is allowed to do nothing (0 MB freed in the 1.0.104 probe), and a forced pass collected the heap
   but kept 307 MB committed against a 55 MB heap. `ShowSelectedSection` schedules it on every
   switch (1.0.105), so a light tab that stays in the two-view cache still settles; do not move it
   back inside `EvictSectionView` alone.
6. **`FriendsSignature` stays a hash**, over the same fields as before.
7. **Page cache changes go through `MaxCachedSectionViews` and `EvictSectionView`.** Eviction calls
   `ReleaseBrowsers` to drop the page's WebView2s; skipping it leaves a hidden browser running.
   `ShouldKeepSectionView` pins an open Discord page (and a focused or busy Brave/Resources page)
   above the limit, because evicting a browser view disposes its WebView and the reload that follows
   drops a Discord voice call. `SectionCacheTests` pins that predicate; do not narrow it back to the
   cache limit alone.
8. **A backdrop decode never exceeds the source width.** `ImageBackdrop.ClampBackdropWidth` exists
because `DecodePixelWidth` above the file's own width upscales it (WPF really produces that size),
and an animated GIF pays for it on every frame; `BackdropDecodeTests` pins the no-upscale rule, the
   frame budget and the still fallback. Do not raise the budget without measuring the frame set: 66
   frames at 1280 px was 405 MB, not a few tens of megabytes. The frames come from
   `ImageBackdrop.DecodeAnimation` now (rule 11), which clamps the same way.
9. **Skia decoding goes through `DecodeSkiaScaled` first.** Do not reach for `SKBitmap.Decode` on a
full image and then resize it: that materialises the source resolution, and `GetPixelSpan().ToArray()`
adds a managed copy of it on the large object heap. Decode through `SKCodec` at a supported scale,
write into native memory, and let `BitmapSource.Create` copy once; `DecodeSkiaFullSize` exists only as
the fallback, and `ImageDecodeTests` pins both the scaled size and the allocation bound.
10. **WebView2 suspension already exists.** `Controls/EmbeddedBrowser` suspends a hidden page with
   `TrySuspendAsync` after 7 seconds (now 3), sets a low memory target while hidden, and releases the
   whole WebView when the section is evicted. Do not add a second suspension mechanism.

11. **The backdrop animation is ours.** Do not put WpfAnimatedGif back to save code: it decoded and then copied every frame, which cost about 45 MB over the frames themselves. `ImageBackdrop.DecodeAnimation` composites through Skia (passing the previous frame index so disposal and partial frames are right), clamps to the source width, and holds only the frames it keeps; `BackdropDecodeTests` pins the width, the frame cap, the loop-time rule and a real GIF round trip.

12. **Store JSON goes to the file as it is written.** `AtomicFile.WriteJson` exists because serializing to a string first costs a second copy of the whole document (a 6 MB store became a 12 MB UTF-16 string plus a 6 MB byte array per save, the largest large-object churn in the process). Do not swap it back to `JsonSerializer.Serialize(value)` + `WriteAllText`; `AtomicFileJsonTests` pins the allocation bound and the staged rename.

13. **A pager moves its page token when the page changes, and the pager resets the scroll.** The hand-written pagers bind `ScrollViewerBehavior.PageToken` on the element that owns their scroll (`WorldsPageToken`, `AvatarPageToken`, `ResultsPageToken`, `ActivityFeedViewModel.PageToken`, `MediaLibraryViewModel.PageToken`, `GroupViewModel.PopupPageToken`). Lists on `PagedList<T>` bind nothing: `PagedList.Publish` bumps `PageToken` only when the visible page changes, and `Controls/ListPager` calls `ScrollViewerBehavior.ResetPageScroll`, which resets the list bound to the page's `Items` and every `ScrollViewer` above the pager. Do not bump the token on a refresh that keeps the same page, or every presence poll would yank the reader to the top. The reset runs twice - immediately and after the layout pass - because rows published after the token, or a row left selected, can otherwise pull the viewport back down. `PagingTests`, `PagerLayoutTests`, `MediaPagingTests` and `PagingScrollTests` pin the token rules and the real-window resets.

14. **Instance history rows are parsed once and appended to.** `InstanceHistoryStore.ReadEvents` keeps the parsed `EventRow`s per account in `_eventCaches` and trusts them only when `COUNT(*)` and `MAX(id)` still match; a live append reads just the rows above the cached id. That removed the second-biggest allocation in the 1.0.91 trace. Anything that edits rows in place (`AssignPlayerUserId`) or removes them must call `InvalidateEventRows()`; appends must not clear the cache, because that is the whole saving. `InstanceHistoryTests` pins the allocation bound, append-versus-fresh accuracy and the out-of-order import fallback. 1.0.94 keeps the grouping and the finished entries on that same cache entry (`GroupRows`, `GroupState`), so a refresh regroups only the appended rows and rebuilds only the open group; a cached entry is reused only while its `LocationRow` is unchanged.

15. **Invite replies only work on recent notifications.** `POST invite/{id}/response` is the documented route for both `invite` and `requestInvite`, but VRChat drops old notifications from the set it will answer and replies with 404 "Notification not found". Invites are persisted on purpose, so a row can outlive that set. Treat the 404 as expiry (`NotificationHasExpired`): explain it, remove the row, and never report it as a successful decline. Do not "fix" it by trying another endpoint; there is nothing left on the server to answer.

16. **Stored location metadata is cached per account.** `ReadLocationsCached` hands out one shared dictionary; nothing may mutate it. Any path that inserts, updates or deletes a `gamelog_location` row must bump `_locationVersion` (the continuity importers only read the table, and the `COUNT(*)`/`MAX(last_updated_at)` check covers a store from elsewhere), or a rename will keep showing the old world name. `ARefreshDoesNotReReadEveryStoredLocation` pins both the allocation bound and the rename-after-warm accuracy.

17. **Clearing a notification is local and persistent.** `ClearNotification`/`ClearAllNotifications` add the ids to `_clearedNotificationIds`, remove the rows and call `PersistNotifications`; they do not call VRChat. Decline (`DeclineNotificationAsync`) is the one that hides or answers on the server, and Accept/reply are unchanged. Do not clear `_clearedNotificationIds` on a refresh - that is what stops a cleared invite from coming back until a new notification with a new id arrives. The per-filter versions (`ClearFilteredNotifications`, `MarkFilteredNotificationsReadAsync`) read `_notificationsView` rather than `Notifications`; do not switch them to the full collection, or the buttons would repeat the header's Clear all. `NotificationPersistenceTests.MarkingOneFilterReadOnlyMarksWhatItShows` and `ClearingOneFilterLeavesTheOtherFiltersAlone` pin both rules. The bulk clears go through `ConfirmClearConfirmationCommand`; do not call the `Perform*` methods from a button, or the confirmation is bypassed.

18. **The Media tab hands its library back when it is left.** `MediaLibraryViewModel.ReleaseData`
   clears `_allItems`, `_itemsByFolder`, `_photoCache` and the open viewer, rebuilds `PageCards` so
   the 48 reusable cards stop holding rows, and cancels the background metadata pass; it returns
   false while a scan is running so the window retries. Leaving Media releases it at once
   (`MediaDataGrace` is zero, like the avatar library) instead of after the 90 s grace, because the
   rows plus cards plus the pass came to hundreds of megabytes while the disk index still paints the
   grid on return. `LeavingTheMediaSectionHandsItsLibraryBackStraightAway` and
   `ReleasingTheLibraryDropsTheRowsTheCardsAndTheViewer` pin it.

19. **A decode width stays within twice the drawn width.** `ImageDecodeBudgetTests` fails the suite for any `AsyncImage` whose `DecodeWidth` exceeds 2x the nearest ancestor `Width` (96 px floor). It skips a picture with no sized ancestor - a full-width hero or lightbox - so those still need a look by eye. When adding an `AsyncImage`, copy    the width from the box it sits in rather than inventing one.

20. **Sign out goes through its confirmation.** `LogoutCommand` opens the card; only
   `ConfirmLogoutCommand` calls `LogoutAsync`. Do not bind a Sign out button straight to `LogoutAsync`
   or to a new command that signs out, and do not remove the `SignOutLocally` close: the saved
   cookie is deleted with no backup, so an accidental click is unrecoverable. The expiry paths
   (`SignOutLocally` from auth failures) must stay prompt-free. Escape must cancel the card through
   `CancelLogoutCommand` and never reach `LogoutAsync`; keep its branch first in
   `OnPreviewKeyDown` so it runs before the overlays underneath. `SignOutConfirmationTests` pins all
   of it, including `EscapeCancelsTheConfirmationAndNeverSignsOut`.

21. **Every overlay answers Escape, in z-order.** `MainWindow.OnPreviewKeyDown` closes the topmost
   layer only, and the chain is the audit: sign-out card (30, keep it first - it is opened last and
   its backdrop blocks the window, so nothing above it can also be open), update prompt (400),
   advanced launch (62), response composer (61), invite composer (60), favorite slot picker (50),
   avatar details (40), launch chooser (35), group info and the profile's group list
   (`ProfileZIndex + 1`, the profile's own layers), then the friend profile (30/34) and instance
   history (32) in whichever order `ProfileZIndex` against `InstanceHistoryOverlayZIndex` picks,
   recent players (25), friend changes (24), friend locations (23), boop preview (20), world dialog
   (20), then the Instance page (a popup section, `CloseInstanceCommand`), then browser focus. The
   Instance page is last because a profile or world dialog opened from its roster sits on top. Inner layers close before their parent: the slot picker before avatar
   details, advanced launch before the launch chooser, group info and the group list before the
   profile, and an open session detail runs `BackCommand` before the history popup's `CloseCommand`.
   A new overlay needs a branch here and a case in `PopupEscapeTests`; if it opens over another
   popup, put its branch first and test both steps. `EscapeOverlayAuditTests` enforces the branch half:
   it reads every `Panel.ZIndex` element from `MainWindow.xaml` and `Controls/ContinuityView.xaml` and
   fails when one has no `x:Name` or no entry in its branch table, so this audit cannot drift silently.
   Page-local layers follow the window ones, because one page is shown at a time: Continuity's session
   sheet, people detail and worlds detail in `Controls/ContinuityView.xaml`, then the media picture
   viewer (10), the moderation member card (6), and the boop preview (20). Context has no popup of its
   own - its rows open a profile or a Continuity layer, both covered above - so do not add a Context
   branch for a layer that does not exist.

22. **Back to sign-in parks the session; Sign out ends it.** `MainViewModel.ReturnToSignIn` re-saves
   the current cookie (only when `RememberSession`), calls `VrcApiClient.ParkSession`, then
   `SignOutLocally`, and never touches `auth/logout`: that call invalidates the cookie, and the saved
   account could no longer sign itself back in. Do not route `ReturnToSignIn` through
   `_api.LogoutAsync`, and do not make `LogoutCommand`/`ConfirmLogoutCommand` park instead - rule 20
   keeps a real sign out behind its confirmation. Both sign-in surfaces run
   `MultiAccountViewModel.SwitchAccountCommand`, so a saved session has one switch path.
   `SavedAccountSignInTests` pins the login list, the surviving cookies and the real-window route
   from the Accounts page; `MultiAccountService`'s internal folder constructor keeps those tests out
   of the real accounts folder.

23. **A popup backdrop ignores presses for 400 ms after it appears.** The backdrop fills the window,
   so it lands under the pointer during the click that opened the popup; without the guard the
   second press of that gesture (a double-click, or a chattering mouse button) closes the popup on
   the spot. Every backdrop button carries `Cursor="Arrow"` and
   `controls:OverlayBackdropGuard.Protect="True"`; do not remove either. The guard swallows only a
   left `PreviewMouseDown`, only inside `GuardMilliseconds`, so Escape and the X button still close
   immediately and a deliberate backdrop click still works. `OverlayBackdropGuardTests` pins the
   timing (through `OverlayBackdropGuard.Clock`, which `TestHooks.ResetAll` resets) and audits every
   `Cursor="Arrow"` element in the XAML, so a new backdrop without the attribute fails the suite.

24. **A world opened from a location pins that instance.** `OpenWorld`'s location and note go into
   `WorldDialogViewModel`, which keeps the instance first in `Instances` (`IsFocus`) even though
   VRChat omits private invites from a world's visible instances. Do not turn the focus row back
   into a plain lookup of `slimInstances`, and do not open the world dialog from a profile or the
   friend-locations list without closing that popup first: both sit above the dialog, so otherwise
   the dialog opens invisibly behind them. Group instances are created with `type: "group"`, the
   `grp_…` id as `ownerId`, and `groupAccessType` - never as a user-owned `hidden`/`friends`
   instance.

25. **A style used in a row comes from a scope that row can see.** `ProfileGhostButton`,
   `ProfileSecondaryButton`, `ProfilePrimaryButton`, `ProfileSectionLabel` and `ProfileMutedText` are
   declared inside the friend profile's `ScrollViewer.Resources`, so they exist only under that
   scroll viewer. Using one in a friend-locations row threw `XamlParseException` at the first
   measured row and took the window down (1.0.123). Use the window/App-level style (`GhostButton`,
   `SecondaryButton`, `PrimaryButton`) anywhere else, and render the row in a real window in tests:
   `FriendLocationsRowTests` and `PopupRowRenderTests` exist because an empty popup never
   instantiates its template.

26. **An account row shows the profile picture, with the letter as fallback.** The picture lives in
   the account's stored profile (`imageUrl` in `<accountId>.json`) and is captured when the session
   is saved or switched, from the same `PickAvatarThumbnailUrl` order every list uses.
   `RegisterAccount(..., imageUrl)` keeps an existing URL when given none, and
   `SetAccountImageUrl` ignores blanks, so a profile without artwork never erases an icon. All three
   templates put `controls:AsyncImage` over the `Initial` TextBlock: the signed-in header binds
   `MultiAccountViewModel.ActiveAccountImageUrl`, the two lists bind `AccountEntry.ImageUrl`, and an
   empty URL renders nothing so the letter shows. `EveryAccountRowShowsTheProfilesPicture` reads the
   live visual tree; it and the store cases must keep passing.


### Virtualization: what is real and what is not

- `Controls/VirtualizingWrapPanel` is a real virtualizing panel for fixed-width card grids. It finds
  the page's `ScrollViewer`, keeps only the cards in the viewport plus `CacheViewports`, and reports
  the full height so the page scrollbar stays honest. The worlds list and all three avatar grids use
  it, and `AvatarTabSwitchTests` finds it there. Its `EstimatedItemHeight` is the card's measured
  height: if a card's layout changes, update that number or the scrollbar and the realized band
  drift.
- The **activity feed is not actually virtualized**. `ActivityFeedViewModel.PageSize` is 25 and the
  list uses a `VirtualizingStackPanel`, but it sits in a `StackPanel` inside the page's
  `ScrollViewer`, so it is measured at infinite height and realizes all 25 rows. That is safe at 25
  rows and is why the panel choice changed nothing on screen; it is not a claim that a much longer
  feed would stay cheap.
- The **media library is paged, not virtualized**, on purpose: 48 fixed `MediaCard` slots in
  `MediaLibraryViewModel.PageCards`, reused across pages. Do not turn it into an unbounded
  collection.
- Every other `WrapPanel` in the window is a short chip, tag or filter list. Leave it: a virtualizing
  panel there buys nothing and changes focus order and hit-testing.

### Open work

1. **Confirm the freezes are gone.** The 1.0.80 log had 26 stalls of 5.2-6.1 s in about nine
   minutes, `activity-poll` at an average 1480 ms, and `instance-history` at 238-299 ms on the UI
   thread. No 1.0.85 log has been read yet. Ask the user for
   `%LOCALAPPDATA%\VrcCompanion\lifecycle.log` - reading it is safe; launching the app is not, it
   writes the real profile - then compare against those numbers.
2. **The activity feed could be truly virtualized**, but only by restructuring the page: give the
   list its own bounded scroll host (a `*` row in the page grid, with the header and filters outside
   it) or a row-oriented viewport-aware panel. Paging must survive: `ActivityFeedViewModel.PageToken`
   and `Behaviors/ScrollViewerBehavior` are what reset the scroll when the page changes, and the
   pager drives `PreviousPageCommand`/`NextPageCommand`. Ship it as its own change, with a test that
   paging still resets scroll, and check the wheel and the nested scrolling by hand. Do not do it as
   a drive-by while fixing something else.
3. **Look at the six panels that lost their shadow** - notification detail, boop preview, group
   details, friend detail, avatar detail, and the browser shields panel. None were inspected on
   screen after the change, because that needs the GUI. If one reads as detached from its backdrop,
   add a baked border rather than the blur.

The records of the pass are in `artifacts/`: `test-run-1083.log` to `test-run-1085.log`, and
`release-notes-1.0.83.md` to `release-notes-1.0.85.md`, which say what each release claimed and what
it left undone. Read those instead of trusting a summary.

## Reading a freeze from the lifecycle log

`%LOCALAPPDATA%\VrcCompanion\lifecycle.log`, written through
`UserDataPaths.Combine("lifecycle.log")`. The lines that matter:

    ui stall 5420ms cpu=5310ms of 5420ms burning cpu across activity-poll
    ui stall 1180ms cpu=21ms of 1180ms blocked across realtime
    ui job instance-history 274ms
    window-ready 812ms

`cpu=` is the UI thread's own processor time inside the gap: at or above 75 % of the gap the line
says `burning cpu`, at or below 15 % `blocked`, between the two `mixed`, and `unknown` when the
clock could not be read. A slow `ui job` line is wall-clock across its awaits, not UI-thread time: a
1480 ms `activity-poll` whose parse is in `Task.Run` is mostly waiting, so the `cpu=` reading on the
stall line is what decides whether the thread was doing the work.

## Releasing

Bump `<Version>` in `VrcCompanion/VrcCompanion.csproj` in the change that ships, write
`artifacts/release-notes-<version>.md` (it becomes the release body, so keep its "honest notes"
honest about what is still paged or unverified), commit, push, wait for green, then:

    powershell.exe -NoProfile -ExecutionPolicy Bypass -File build/pack-release.ps1 `
        -Version 1.0.86 -NotesFile artifacts/release-notes-1.0.86.md

The script needs a clean tree, a pushed `HEAD` and a csproj version that matches, and it builds,
packages a delta against the previous release and uploads. It takes about three minutes and outlives
a single foreground command: run it in the background to a log and poll the log. Afterwards
`-VerifyOnly` re-checks feed/asset parity and the delta chain without publishing.

Known failure modes: a transient `gh` 401 during publish leaves a packed version in
`artifacts/releases`, which blocks `vpk pack` on the retry - move that output aside first; a
transient `gh` failure on an older release makes verification exit 3, which `-VerifyOnly` clears
when the release itself is fine.

Checks on a commit:

    gh api "repos/Richy-Chu/KawaiiVrc/actions/runs?head_sha=<sha>" \
        --jq '.workflow_runs[] | "\(.name):\(.status):\(.conclusion)"'

`test-suite.yml` runs on every push; `lint-workflows.yml` only on paths under `VrcCompanion.Tests/`,
`build/` or `.github/workflows/`, so a commit that touches only app XAML gets no lint run - that is
the path filter, not a failure. `release-verify.yml` runs nightly against the published releases.
Never weaken a test to get a workflow green.

## Never write to the real profile

The installed app keeps the user's session in `%LOCALAPPDATA%\VrcCompanion`. A test that
reaches it can clear the real saved session and sign the user out. Test stores go through the
seams in `VrcCompanion/Services` (`UserDataPaths`, `VrcLogPaths`), which the module initializer
points at a scratch folder before any test runs. Do not add a store that builds the profile
path itself: `ProfileIsolationTests` scans every production source file for that.

The same rule covers a manual check: launching the app writes that folder, so a visual check of the
window is the user's to run, not the agent's. Reading `lifecycle.log` and `crash.log` from there is
safe and is how a freeze is diagnosed.

`RealProfileWatch` records the real profile in the module initializer and compares it when the
suite ends. The verdict is printed from
`%TEMP%\VrcCompanionTests\logs\guard\<run>\profile-guard-note.txt` by MSBuild after VSTest,
because the runner drops a passing test's output. A filtered run hands its baseline to a second
guard pass (`VRCC_PROFILE_GUARD_REPLAY=1`), so a filtered run still goes red on a leak. A run
that changes the profile while the installed app is running is reported as inconclusive rather
than failed: the app writes those files too.

Each run gets its own `<run>` folder, so two suites running at once cannot read each other's
baseline and pass a leak. The project makes the folder when it is evaluated and hands the test
host the path in a generated runsettings file (`VRCC_PROFILE_GUARD_DIR`); a run started without
the project - the test explorer, a bare `dotnet vstest` - names its folder after its test host's
pid instead. `RealProfileWatch.RunRetention` is the one place that day is written: the guard
deletes run folders past it at the next run's start, so the folder does not grow with every run,
and the post-run check reads the same value out of `RealProfileWatch.cs` rather than keeping a
copy. A folder still inside the day is named with its age, so a crashed run's baseline is not lost
between the run that left it and the next prune, and one past it is taken by the check itself,
because no run has started since to prune it - which is what a crash after the last run in a job
leaves. A name `PruneOldRuns` cannot
read is one it never prunes, so the check refuses that folder and keeps it as evidence.

A run that leaves no baseline at the path MSBuild gave it fails the run
(`FailOnMissingGuardBaseline`), so a hand-off that silently stops working cannot pass: without
it the replay pass would skip and the note would never print. Listing tests is the one run
exempt, since it never starts the guard.

## One copy at a time

`SingleInstance` keeps one KawaiiVrc per signed-in Windows user. `Program.Main` claims a `Local\`
named mutex before any WPF work; a launch that finds it taken asks the running copy to come
forward and returns without building a window or a view model, which is why `App.xaml` names no
`StartupUri` and the one window is made in `App.OnStartup`, after the claim is settled. The
running copy answers later launches on a named pipe and calls `MainWindow.BringToFront` on its
dispatcher. Two copies must never run: they share the one saved VRChat session and VRChat
rotates the auth cookie on nearly every request, so the copy that loses the race 401s and clears
the saved session for both - and they would both write chatbox input and the same settings file.
`SingleInstanceTests` drives the claim, the hand-off, a hand-off nobody answers and the refusal
to let a second copy serve the pipe, each with its own mutex and pipe name. `AppStartupTests`
drives the startup wiring itself on the host's one application: with a second claim in place,
`App.RunStartup` returns false, stops once, and never calls the shell factory, so no window and
no view model exist to touch the saved session.

## When something throws

A UI-thread failure is logged and the window stays up, because a layout or render error can fire
on every measure pass and one dialog per pass would bury the app. `CrashLog` writes one entry per
kind of failure per run - type, throwing method and message - and keeps the file to its cap,
rotating the previous generation to `crash.log.1`, so a failure that repeats costs one line
rather than one per pass and the log cannot fill the disk. The same log takes an unobserved task
failure (`TaskScheduler.UnobservedTaskException`), which would otherwise stay silent until exit.
A command's failure is not a crash and must not reach the dispatcher: `AsyncRelayCommand` reports
it to the lifecycle log, or to the `onFailure` a test hands it, and the button comes back either
way (`AsyncCommandTests`).

## Long sessions

`VrcApiClient` caches user, profile, mutual, world, group-list and cosmetic responses, and each
of those caches is a `BoundedCache` with a ceiling: a read refreshes the entry's place in the
order, and the least recently read entry goes when the cap is reached. Freshness stays the
caller's rule - an entry carries the moment it was fetched - and `ClearCaches` on sign-out still
drops everything. No cache in the client is unbounded, because the app is expected to run for
days; `BoundedCacheTests` decides the cap and the order it evicts by.

## The scratch sweep

`TestProfile` (`VrcCompanion.Tests/TestProfile.cs`) gives each run a folder of its own and
points the process's temp at it: `TMP` and `TEMP` are set to `%TEMP%\vrc-companion-tests-<pid>`
in the type's static constructor. `Path.GetTempPath()` reads those variables on every call, so
that one assignment is the seam for the whole suite - store folders, media caches, loose files
named after a GUID, the WebView2 profile, and any path a test builds itself all land inside the
run's folder, with no call site changed. Never build a test path from the system temp: read
`TestProfile.RealTemp`, which was captured before the redirect.

Because everything is in one folder, the sweep has nothing to weigh: it deletes folders whose
process is gone (including a one-hour rule for pids Windows has since reused) and leaves
everything else alone. `SweepFinishedRuns` takes the moment it judges against, so that hour is
decided by cases a minute either side of it, and on it, rather than by how fast the runner is. The
post-run check reads that same hour, so neither calls a folder litter the other would take, and
neither fails one for a process that is not its run. Two suites at once write in different folders and never touch each
other. The run deletes its own folder at the end of its last collection (`ScratchCleanup`),
not at process exit: a test host that has reported every result is not obliged to run its exit
handlers, and one CI run left its whole scratch behind that way. The exit handler stays only as
a backstop for runs that never reach the last collection.

What survives are Chromium's own temp files: zero-byte `<guid>.tmp` files WebView2's browser
processes write into `%TMP%`, which is now the run's folder. They come and go while the browser
runs, and the last two are still open when the cleanup deletes the folder, because the browser
process lives as long as the host. No test or product call site writes that name, and nothing
can close the browser first: `CoreWebView2Environment` is one process-wide `Lazy` with no
shutdown, and WebView2 has no per-browser temp directory, so the files have to land in `%TMP%`.
A file held that way cannot be deleted from inside the host at all, so the run does not try: it
leaves the folder where it is and writes `cleanup-deferred.txt` inside it, naming its own pid,
the moment it gave up and every file an exclusive open found still held - a read, so a
read-only file is not mistaken for a lock. A folder can also be what stopped the delete with
nothing held inside it - an empty one whose own handle is still open - so the note names every
folder the trim could not take with a `dir:` line of its own, and the check needs at least one
file or folder in the note, because one that names neither shows nothing about what was in the
way. The next run's sweep takes the folder once that pid is gone. The post-run check accepts a
leftover folder only when that note names the folder's own dead pid, every file it names was a
zero-byte `.tmp`, and the folder holds nothing else it does not name: cleanup deletes every file
it can before writing the note, so a file left out of it is one the run could not delete and did
not explain. A folder with no note - a run whose cleanup never ran - fails the job, and so does
one whose note names a locked store file or whose folder still holds a store file the note never
mentions. The note's own `utc:` line has to be recent too: the sweep takes a deferred folder on
the next run's startup, so one older than two
hours was not swept, and the check takes it itself instead of letting it stand - locally that
usually just means nobody has run the suite since. A note dated ahead of the clock is the same
folder from the other side: its age is negative and only walks towards the bound, so the folder
would stand for as long as the stamp is wrong. More than five minutes ahead is not skew any clock
leaves, so such a note is due now and the check takes it, while a note a few minutes ahead ages
into the past on its own. Age is the one thing forgiven: a stale note, or one dated hours ahead,
that names a locked store file, or sits beside a file it does not name, still fails and keeps
the folder, because that folder is evidence rather than litter. A stale folder the check cannot
delete fails too, so a take never turns into a silent skip - including a delete that reports no
error and leaves the folder where it was. The check ages a note against `-Now` when it is given,
so the two-hour bound is decided by one pinned clock one minute either side of it, and on it,
rather than by whatever the machine's clock says while the test runs. A failure also lands on the
run page, where a red push is actually read: one `::error` annotation naming the first folder with
its age and reason, and a step summary table carrying every folder. One annotation rather than
one per folder, because GitHub renders ten per step and drops the rest while the summary has no
such cap. A passing run writes neither, and the planted cases assert both channels. A path the
check cannot list fails the job in its own right: a missing `%TEMP%`, or a file where the folder
should be, is not an empty folder, so it is reported as `Scratch could not be checked` - one
annotation and one summary row naming the path and why nothing was judged - instead of passing.
A pid accounts for a folder only while its process runs and the folder has been touched inside the
hour - the hour the sweep retires one by - so a folder nothing has touched for that long is a
finished run's however live the pid is, and is judged by its note exactly as a dead pid's folder
is. Without that hour the check failed such a folder for a process that is not its run, and kept
failing it while the sweep would have taken it.

The WebView2 profile is the one thing that never lives in the run's folder: its browser holds it
open for the host's whole life, so it gets `%TEMP%\vrc-companion-browser-<pid>` and the next
run's sweep reclaims it once that pid is gone. The check judges those folders rather than listing
them: a profile may wait for the sweep only while its name parses to a pid which no process holds,
or which has not touched the folder for the sweep's hour. A name no sweep can read, or a pid still
alive and still touching the folder when the run is over, fails the job.
A run therefore leaves nothing but a browser profile and a deferred folder that says why,
and both are held to the rules above. The guard's own run folders, under
`%TEMP%\VrcCompanionTests\logs\guard`, are outside the run's temp and are judged by their one
rule: a folder inside the day the guard keeps one for waits, named with its age, and one past
that day is taken, since nothing was left to prune it.

`DeferralNoteContractTests` exercises the writer and the reader as a pair by running the real
script over notes this project wrote, so CI decides the accepting path too. It plants both halves
of the stale rule by asking `RecordDeferral` for a note dated four hours back: over files nobody
holds any more, which the check must take, and over a locked store file, which it must refuse and
leave standing. It is also the one place the two-hour bound is planted - a minute inside, exactly
on it, a minute past - because the note and the check have to be aged against the same clock, and
only here does a clock reach both. `build/test-assert-temp-clean.ps1` therefore plants no case
near the bound: its notes are written by hand, so an age it chose itself would pin the reader
while the writer stayed free to disagree with it. It does plant the
skew grace itself - a note exactly five minutes ahead waits for the sweep, one a second past it
is taken, a note six hours ahead is taken and one six hours ahead that names a locked store file
is refused and kept - because that rule lives only in the reader, and each case pins the same
clock on the check. The hour a live pid accounts for a folder is planted on both sides instead,
because both read it: `TestScratchTests` decides the sweep's edge with a handed-in clock, and the
harness plants the check's on the same edge, one case a second inside it and one a second past,
for a run folder and for a browser profile. The guard's day is planted in the harness instead: the
age is stamped on the planted folder, so a case on the day and one a second past decide that edge
without a second clock. Its value is not repeated in the harness either: it is written once, in
`RealProfileWatch.RunRetention`, the check reads it from that source, and a case that lands on the
wrong side because the value moved turns red and has to be re-planted on purpose. The folder a run
could not delete is planted in the pair's tests as well, and for the same reason it is not in the
harness: only a real open handle makes a delete refuse an empty folder, so that case holds one
while the project's note names the folder and the check accepts it.

The guard's files are the exception: they live under `%TEMP%\VrcCompanionTests\logs` (real
temp, via `TestProfile.RealTemp`) because MSBuild reads them after the run from outside this
process.

`TestScratchTests` keeps both rules honest: that `Path.GetTempPath()` resolves inside the run's
folder, and that the sweep takes a finished run's folder while leaving a live one alone until it
has gone untouched for the hour, which is how a reused pid stops keeping litter. Set
`VRCC_KEEP_TEST_SCRATCH=1` to keep a failing run's files: the whole folder stays at
`%TEMP%\vrc-companion-tests-<pid>`, and the next run sweeps it at startup.

## CI

`lint-workflows.yml` runs on pushes and pull requests that touch `VrcCompanion.Tests/`,
`build/` or `.github/workflows/`: `verifier` runs the release-verifier self-tests
(`build/test-exit-codes.ps1`, `test-feed-parity.ps1`, `test-drift-report.ps1`,
`test-assert-temp-clean.ps1`, `test-retry-failed-tests.ps1`), `actionlint` lints the workflows, the pre-push hook and
`build/*.ps1` with PSScriptAnalyzer, and `profile-guard` on `windows-latest` runs
`build/test-profile-guard-red.ps1`, which requires one filtered run to exit 1 on a fabricated
baseline.

`test-suite.yml` runs on every push and is the only job that runs all 1002 tests. When a test
fails, `build/retry-failed-tests.ps1` re-runs only the failed tests once: it plans the filter
from the run's `trx`, reports what passed on retry as a warning and in the step summary, and the
job stays green - a flaky test must not redden an otherwise good commit, but it must not be
hidden either. A test that fails twice fails the job, and a first run that fails more than five
test cases is not retried at all: a broad failure is the commit's, not the runner's. Cases, not
method names, are counted, so a theory that fails most of its rows reads as broken rather than as
one flake. Every run is bounded per test by `--blame-hang-timeout 2m`: a hung test aborts the run
in two minutes and leaves a blame sequence naming it, instead of running out the job's clock with
nothing recorded. An abort keeps no results at all, so for a hang the retry re-runs the whole
suite rather than a filtered set - everything after the hang never ran - and it applies the same
bound, so the re-run cannot hang either. The sequence files ride along in the artifact. The job finishes with
`build/assert-temp-clean.ps1`, which fails it when a `vrc-companion-tests-*` folder is still in
`%TEMP%` without a `cleanup-deferred.txt` naming that folder's own pid - the only litter a run
can leave, and the only folder allowed to wait for the next run's sweep. A `%TEMP%` it cannot list
- missing, unreadable, or a file - fails the step before any folder is judged. The step runs even when
the tests fail, so a red run still reports what it left. Run the script by hand after a local run
to get the same verdict.

## Commits

Imperative subject, then a short body that says why. No AI attribution and no trailers.
