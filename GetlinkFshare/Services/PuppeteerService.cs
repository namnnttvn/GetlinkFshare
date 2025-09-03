using GetlinkFshare.Exceptions;
using GetlinkFshare.Models;
using GetlinkFshare.SignalRHub;
using GetlinkFshare.Workers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace GetlinkFshare.Services
{
    public class PuppeteerService : IAsyncDisposable
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger<PuppeteerService> _logger;

        // Browser theo account
        private readonly ConcurrentDictionary<int, IBrowser> _browsers = new();
        private readonly ConcurrentDictionary<int, SemaphoreSlim> _accountGates = new();


        // Accounts đã login OK
        private readonly ConcurrentDictionary<int, byte> _readyAccounts = new();
        private void MarkReady(int id) => _readyAccounts[id] = 1;
        private void MarkNotReady(int id) => _readyAccounts.TryRemove(id, out _);
        public IReadOnlyList<int> GetReadyAccountIds() => _readyAccounts.Keys.OrderBy(x => x).ToArray();
        public bool IsAccountReady(int accountId) => _readyAccounts.ContainsKey(accountId);

        // ====== OVERRIDE CREDENTIALS (tuỳ chọn) ======
        private readonly ConcurrentDictionary<int, (string LoginUrl, string Username, string Password)> _credOverrides = new();

        // Gán override cho 1 account trong runtime (ưu tiên dùng thay vì appsettings)
        public void SetCredOverride(int accountId, string loginUrl, string username, string password)
            => _credOverrides[accountId] = (loginUrl, username, password);

        // Xoá override, quay lại dùng appsettings
        public bool ClearCredOverride(int accountId)
            => _credOverrides.TryRemove(accountId, out _);

        // ==== FLAGS & SNAPSHOTS ====
        private int _allLoginReady = 0;
        private int _allInfoReady = 0;
        public bool IsAllLoginReady => Volatile.Read(ref _allLoginReady) == 1;
        public bool IsAllGetInfoReady => Volatile.Read(ref _allInfoReady) == 1;
        private void SetAllLoginReady() => Interlocked.Exchange(ref _allLoginReady, 1);
        private void ResetAllLoginReady() => Interlocked.Exchange(ref _allLoginReady, 0);
        private void SetAllInfoReady() => Interlocked.Exchange(ref _allInfoReady, 1);
        private void ResetAllInfoReady() => Interlocked.Exchange(ref _allInfoReady, 0);

        public IReadOnlyList<int> LastReadyAccountIds { get; private set; } = Array.Empty<int>();
        public IReadOnlyList<(int AccountId, StorageInfo Info)> LastStorageSnapshot { get; private set; }
            = Array.Empty<(int AccountId, StorageInfo Info)>();

        // Base folder profile
        private static readonly string BaseProfilesDir =
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "chrome-profiles"));

        public PuppeteerService(IConfiguration configuration, ILogger<PuppeteerService> logger)
        {
            _configuration = configuration;
            _logger = logger;
            Directory.CreateDirectory(BaseProfilesDir);
        }

        // ======= Helpers cấu hình & lifecycle =======

        private static string ProfileDirFor(int accountId) =>
            Path.Combine(BaseProfilesDir, $"chrome-profile-{accountId:D3}");

        private record Creds(string LoginUrl, string Username, string Password);

        private Creds GetCreds(int accountId)
        {
            // ƯU TIÊN: nếu có override trong bộ nhớ thì dùng luôn
            if (_credOverrides.TryGetValue(accountId, out var ov))
                return new Creds(ov.LoginUrl, ov.Username, ov.Password);

            // phần cũ của bạn — đọc theo accountId, fallback TargetWebsite (giữ nguyên)
            var acc = _configuration.GetSection($"TargetWebsite:Accounts:{accountId}");
            var loginUrl = acc["LoginUrl"];
            var username = acc["Username"];
            var password = acc["Password"];

            if (string.IsNullOrWhiteSpace(loginUrl) ||
                string.IsNullOrWhiteSpace(username) ||
                string.IsNullOrWhiteSpace(password))
            {
                var def = _configuration.GetSection("TargetWebsite");
                loginUrl ??= def["LoginUrl"];
                username ??= def["Username"];
                password ??= def["Password"];
            }

            if (string.IsNullOrWhiteSpace(loginUrl) ||
                string.IsNullOrWhiteSpace(username) ||
                string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(
                    $"Thiếu cấu hình đăng nhập cho accountId={accountId} (LoginUrl/Username/Password)");
            }

            return new Creds(loginUrl!, username!, password!);
        }

        private int[] GetConfiguredAccountIdsOrFallback()
        {
            var accs = _configuration.GetSection("TargetWebsite:Accounts")
                                     .GetChildren()
                                     .Select(s => int.TryParse(s.Key, out var id) ? id : (int?)null)
                                     .Where(id => id.HasValue)
                                     .Select(id => id!.Value)
                                     .Distinct()
                                     .OrderBy(x => x)
                                     .ToArray();
            return accs.Length == 0 ? new[] { 1 } : accs;
        }

        private static void TryCleanupProfileLocks(string userDataDir)
        {
            try
            {
                if (!Directory.Exists(userDataDir)) return;
                string[] cand = { "SingletonLock", "SingletonCookie", "SingletonSocket", "DevToolsActivePort" };
                foreach (var name in cand)
                {
                    var p = Path.Combine(userDataDir, name);
                    if (File.Exists(p)) File.Delete(p);
                }
            }
            catch { /* ignore */ }
        }

        private static string ProfileDirForBackup(string userDataDir)
        {
            var ts = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            return $"{userDataDir}.bak_{ts}";
        }

        private async Task<IBrowser> GetOrCreateBrowserAsync(int accountId)
        {
            if (_browsers.TryGetValue(accountId, out var existing) && !existing.IsClosed)
                return existing;

            var gate = _accountGates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                if (_browsers.TryGetValue(accountId, out existing) && !existing.IsClosed)
                    return existing;

                var userDataDir = ProfileDirFor(accountId);
                Directory.CreateDirectory(userDataDir);

                var fetcher = new BrowserFetcher();
                await fetcher.DownloadAsync();

                TryCleanupProfileLocks(userDataDir);

                IBrowser? browser = null;
                Exception? lastEx = null;

                for (var attempt = 1; attempt <= 2; attempt++)
                {
                    try
                    {
                        var launchOptions = new LaunchOptions
                        {
                            UserDataDir = userDataDir,
                            Headless = true,
                            Args = new[]
                            {
                                "--no-sandbox","--disable-setuid-sandbox","--disable-dev-shm-usage",
                                "--disable-gpu","--disable-extensions","--no-first-run","--no-default-browser-check"
                            }
                        };

                        browser = await Puppeteer.LaunchAsync(launchOptions);

                        try
                        {
                            var client = await browser.Target.CreateCDPSessionAsync();
                            await client.SendAsync("Browser.setDownloadBehavior", new { behavior = "deny" });
                        }
                        catch { /* best-effort */ }

                        _browsers[accountId] = browser;

                        await EnsureLoggedInAsync(browser, accountId);
                        MarkReady(accountId);

                        _logger.LogInformation("Đã sẵn sàng browser cho accountId {id} (profile: {dir})", accountId, userDataDir);
                        return browser;
                    }
                    catch (PuppeteerSharp.ProcessException ex)
                    {
                        lastEx = ex;
                        _logger.LogWarning(ex, "Launch Chrome failed (attempt {Attempt}) for accountId {id}", attempt, accountId);

                        if (browser != null)
                        {
                            try { await browser.CloseAsync(); } catch { }
                            _browsers.TryRemove(accountId, out _);
                            browser = null;
                        }

                        if (attempt == 1)
                        {
                            try
                            {
                                var bak = ProfileDirForBackup(userDataDir);
                                Directory.Move(userDataDir, bak);
                                Directory.CreateDirectory(userDataDir);
                                TryCleanupProfileLocks(userDataDir);
                                continue;
                            }
                            catch (Exception exMove)
                            {
                                _logger.LogWarning(exMove, "Không thể backup profile {dir}", userDataDir);
                            }
                        }

                        MarkNotReady(accountId);
                        throw;
                    }
                    catch
                    {
                        if (browser != null)
                        {
                            try { await browser.CloseAsync(); } catch { }
                            _browsers.TryRemove(accountId, out _);
                            browser = null;
                        }
                        MarkNotReady(accountId);
                        throw;
                    }
                }

                throw lastEx ?? new PuppeteerSharp.ProcessException("Failed to launch browser (unknown).");
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task EnsureLoggedInAsync(IBrowser browser, int accountId)
        {
            var page = await browser.NewPageAsync();
            try
            {
                var creds = GetCreds(accountId);

                await page.GoToAsync(creds.LoginUrl, new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.Networkidle2 },
                    Timeout = 30000
                });

                if (await IsLoggedInAsync(page))
                {
                    await page.GoToAsync("https://www.fshare.vn/account/profile" , new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.Networkidle2 }
                    });
                    _logger.LogInformation("Account {id}: đã login sẵn (từ profile).", accountId);
                    
                    return;
                }

                await page.TypeAsync("#loginform-email", creds.Username);
                await page.TypeAsync("#loginform-password", creds.Password);
                await page.ClickAsync("#loginform-rememberme");
                await page.ClickAsync("form#form-signup button[type='submit']");

                await page.WaitForSelectorAsync("div.user__profile",
                    new WaitForSelectorOptions { Timeout = 15000 });
                await page.GoToAsync("https://www.fshare.vn/account/profile", new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.Networkidle2 }
                });

                _logger.LogInformation("Account {id}: đăng nhập Fshare thành công.", accountId);
            }
            catch (Exception ex)
            {
                // ⬇️ CHỤP LẠI MÀN HÌNH KHI LỖI ĐĂNG NHẬP (1 dòng chính, có try/catch bảo vệ)
                try { await page.ScreenshotAsync($"./login_error_{accountId}_{DateTime.Now:yyyyMMddHHmmss}.png"); } catch { }

                _logger.LogError(ex, "Account {id}: Lỗi đăng nhập Fshare.", accountId);
                throw;
            }
            //finally
            //{
            //    //try { if (!page.IsClosed) await page.CloseAsync(); } catch { }
            //}
        }


        private static async Task<bool> IsLoggedInAsync(IPage page)
        {
            try
            {
                var handle = await page.WaitForSelectorAsync("div.user__profile",
                    new WaitForSelectorOptions { Timeout = 7000 });
                return handle != null;
            }
            catch { return false; }
        }

        // ======= Business chính: GetDownloadInfo & GetStorageInfo =======

        public async Task<DownloadInfo?> GetDownloadInfoAsync(string fshareUrl, int accountId = 1, string? filePassword = null)
        {
            var browser = await GetOrCreateBrowserAsync(accountId);
            var page = await browser.NewPageAsync();

            await page.SetRequestInterceptionAsync(true);

            // Hoàn thành khi bắt được direct link
            var tcsDirect = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            static bool IsDirectFshareUrl(string url)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
                return u.Host.EndsWith("fshare.vn", StringComparison.OrdinalIgnoreCase) &&
                       (u.AbsolutePath.StartsWith("/dl/", StringComparison.OrdinalIgnoreCase) ||
                        u.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase));
            }

            // Intercept yêu cầu tải file để CHỈ bắt link và không tải
            page.Request += async (_, e) =>
            {
                try
                {
                    var url = e.Request.Url;

                    if (IsDirectFshareUrl(url) && e.Request.Method == HttpMethod.Get)
                    {
                        if (tcsDirect.TrySetResult(url))
                        {
                            _logger.LogInformation("Account {id}: captured direct-link: {url}", accountId, url);

                            // Tắt interception ngay sau khi có link để tránh side-effect
                            _ = Task.Run(async () =>
                            {
                                try { await page.SetRequestInterceptionAsync(false); } catch { }
                            });
                        }

                        await e.Request.AbortAsync(); // không tải file thật
                        return;
                    }

                    await e.Request.ContinueAsync();
                }
                catch
                {
                    try { await e.Request.ContinueAsync(); } catch { }
                }
            };


            try
            {
                // 1) Mở trang file. Nếu trong quá trình điều hướng bị abort MAIN FRAME
                //    (do redirect sang host download và ta Abort), thì chỉ bỏ qua lỗi
                //    khi đã có direct-link trong tcsDirect.
                try
                {
                    await page.GoToAsync(fshareUrl, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 30000
                    });
                }
                catch (PuppeteerSharp.NavigationException ex)
                {
                    //if (tcsDirect.Task.IsCompleted)
                    //{
                    //    _logger.LogWarning(nex,
                    //        "Navigation failed AFTER capturing direct-link; ignoring (accountId={AccountId}, url={Url})",
                    //        accountId, fshareUrl);
                    //}
                    //else
                    //{
                    //    throw;
                    //}
                }

                // 2) Nếu có ô password thì nhập & submit, chờ 1 trong 2: có link hoặc báo sai pass
                const string pwdSel = "#downloadpasswordform-password";
                var pwdBox = await page.QuerySelectorAsync(pwdSel);

                if (pwdBox != null)
                {
                    if (string.IsNullOrEmpty(filePassword))
                        throw new PasswordRequiredException();

                    const string errSel = "p.mdc-textfield-helptext--validation-msg";
                    var oldErr = await page.QuerySelectorAsync(errSel);
                    if (oldErr != null) await page.EvaluateFunctionAsync("el => el && el.remove()", oldErr);

                    await pwdBox.TypeAsync(filePassword);
                    await page.ClickAsync("button.mdc-button--raised[type='submit']");

                    var waitErr = page.WaitForSelectorAsync(errSel, new WaitForSelectorOptions { Timeout = 20000 });
                    var completed = await Task.WhenAny(tcsDirect.Task, waitErr);
                    if (completed == waitErr && waitErr.Result != null)
                        throw new PasswordIncorrectException();
                }

                // 3) Lấy direct link (đã được set từ interception)
                var directLink = await tcsDirect.Task.WaitAsync(TimeSpan.FromSeconds(25));

                // 4) Thu thập cookie/UA để client tải
                var allCookies = await page.GetCookiesAsync(fshareUrl);
                var fshareCookies = allCookies
                    .Where(c => !string.IsNullOrEmpty(c.Domain) &&
                                c.Domain.EndsWith("fshare.vn", StringComparison.OrdinalIgnoreCase))
                    .Select(c => new CookieParam
                    {
                        Name = c.Name,
                        Value = c.Value,
                        Domain = c.Domain,
                        Path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path,
                        Expires = c.Expires,
                        HttpOnly = c.HttpOnly,
                        Secure = c.Secure,
                        SameSite = c.SameSite
                    })
                    .ToArray();

                var fileName = WebUtility.UrlDecode(Path.GetFileName(new Uri(directLink).AbsolutePath));
                var userAgent = await page.EvaluateExpressionAsync<string>("navigator.userAgent");

                return new DownloadInfo
                {
                    OriginalFshareUrl = fshareUrl,
                    DirectLink = directLink,
                    Cookies = fshareCookies,
                    UserAgent = userAgent,
                    RefererUrl = fshareUrl,
                    FileName = string.IsNullOrEmpty(fileName) ? "download" : fileName
                };
            }
            finally
            {
                try { await page.SetRequestInterceptionAsync(false); } catch { }
                try { if (!page.IsClosed) await page.CloseAsync(); } catch { }
            }
        }

        public async Task<StorageInfo?> GetStorageInfoAsync(int accountId)
        {
            var browser = await GetOrCreateBrowserAsync(accountId);
            var page = await browser.NewPageAsync();
            try
            {
                const string infoUrl = "https://www.fshare.vn/account/inforesource";
                await page.GoToAsync(infoUrl, new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.Networkidle2 }
                });

                const string storageSelector = "div#down-traffic-profile div.account-storage";
                var storageDiv = await page.WaitForSelectorAsync(storageSelector, new WaitForSelectorOptions { Timeout = 15000 });
                if (storageDiv == null) return null;

                var spanElements = await storageDiv.QuerySelectorAllAsync("span");
                if (spanElements.Length >= 2)
                {
                    var usedStorage = await (await spanElements[0].GetPropertyAsync("innerText")).JsonValueAsync<string>();
                    var availableToday = await (await spanElements[1].GetPropertyAsync("innerText")).JsonValueAsync<string>();

                    return new StorageInfo
                    {
                        UsedStorage = usedStorage?.Trim() ?? string.Empty,
                        AvailableToday = availableToday?.Trim() ?? string.Empty,
                        LastUpdated = null
                    };
                }
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Account {id}: lỗi lấy thông tin dung lượng.", accountId);
                //try { await page.ScreenshotAsync($"./storage_info_error_{accountId}_{DateTime.Now:yyyyMMddHHmmss}.png"); } catch { }
                return null;
            }
            finally
            {
                try { if (!page.IsClosed) await page.CloseAsync(); } catch { }
            }
        }

        public async Task<IReadOnlyList<(int AccountId, StorageInfo Info)>> GetStorageInfosAsync()
        {
            ResetAllInfoReady();

            var ready = GetReadyAccountIds();
            var ids = (ready.Count > 0 ? ready.ToArray() : GetConfiguredAccountIdsOrFallback());

            var results = new List<(int, StorageInfo)>(ids.Length);
            foreach (var id in ids)
            {
                try
                {
                    var info = await GetStorageInfoAsync(id);
                    if (info != null)
                    {
                        results.Add((id, info));
                        MarkReady(id);
                    }
                    else
                    {
                        _logger.LogWarning("GetStorageInfosAsync: account {id} trả null, bỏ qua.", id);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "GetStorageInfosAsync: account {id} lỗi, bỏ qua.", id);
                    MarkNotReady(id);
                }
            }

            LastStorageSnapshot = results.ToArray();
            SetAllInfoReady(); // ✅ hoàn tất vòng lấy info (kể cả có account fail)

            return LastStorageSnapshot;
        }

        public async Task<IReadOnlyList<int>> WarmupAllAccountsAsync(CancellationToken ct = default)
        {
            ResetAllLoginReady();

            var ids = GetConfiguredAccountIdsOrFallback();
            var ok = new List<int>(ids.Length);

            foreach (var id in ids)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    await GetOrCreateBrowserAsync(id);
                    ok.Add(id);
                    _logger.LogInformation("Warmup xong accountId {id}", id);
                }
                catch (Exception ex)
                {
                    MarkNotReady(id);
                    _logger.LogError(ex, "Warmup lỗi cho accountId {id}", id);
                }
            }

            LastReadyAccountIds = ok.ToArray();
            SetAllLoginReady(); // ✅ vòng warmup kết thúc (kể cả có account fail)

            return LastReadyAccountIds;
        }

        /// <summary>
        /// Mở (hoặc ép mở mới) browser cho accountId, đăng nhập với cred (override nếu có),
        /// lấy StorageInfo, cập nhật snapshot + cache, và broadcast về mọi client qua SignalR.
        /// Trả về true nếu có info hợp lệ.
        /// </summary>
        public async Task<bool> AddOrRefreshAccountAsync( int accountId, IMemoryCache cache,IHubContext<FshareInfoHub> hubContext, CancellationToken ct = default, bool forceNew = false)
        {
            // ❌ KHÔNG CHO REFRESH: nếu account đang READY thì trả lỗi luôn
            if (IsAccountReady(accountId))
            {
                var msg = $"Account {accountId} is already READY. Refusing to add/refresh.";
                _logger.LogWarning("AddOrRefreshAccountAsync: {Msg}", msg);
                throw new InvalidOperationException(msg);
            }

            try
            {
                // (tùy chọn) đóng browser cũ nếu còn (trường hợp NotReady nhưng browser còn treo)
                if (forceNew && _browsers.TryGetValue(accountId, out var old) && !old.IsClosed)
                {
                    try { await old.CloseAsync(); } catch { }
                    _browsers.TryRemove(accountId, out _);
                    MarkNotReady(accountId);
                }

                // đảm bảo browser + login
                await GetOrCreateBrowserAsync(accountId);

                // lấy info
                var info = await GetStorageInfoAsync(accountId);
                if (info == null)
                {
                    _logger.LogWarning("AddOrRefreshAccountAsync: account {id} trả null StorageInfo.", accountId);
                    MarkNotReady(accountId);
                    return false;
                }
                info.LastUpdated = DateTime.UtcNow;
                MarkReady(accountId);

                // cập nhật snapshot (thêm mới hoặc replace vị trí cũ nếu có)
                var current = LastStorageSnapshot;
                var list = (current is null || current.Count == 0)
                    ? new List<(int AccountId, StorageInfo Info)>()
                    : new List<(int AccountId, StorageInfo Info)>(current);

                var idx = list.FindIndex(x => x.AccountId == accountId);
                if (idx >= 0) list[idx] = (accountId, info); else list.Add((accountId, info));
                LastStorageSnapshot = list.OrderBy(x => x.AccountId).ToArray();

                // cache cho Hub khi client mới kết nối
                var cacheEntryOptions = new MemoryCacheEntryOptions().SetAbsoluteExpiration(TimeSpan.FromHours(2));
                cache.Set(FshareInfoWorker.CacheKey, LastStorageSnapshot, cacheEntryOptions);

                // broadcast cho tất cả client (mảng { accountId, info })
                var payload = LastStorageSnapshot.Select(x => new { accountId = x.AccountId, info = x.Info }).ToArray();
                try { await hubContext.Clients.All.SendAsync("ReceiveStorageInfo", payload, ct); }
                catch (Exception exPush)
                {
                    _logger.LogWarning(exPush, "AddOrRefreshAccountAsync: lỗi SignalR broadcast account {id}.", accountId);
                }

                _logger.LogInformation("AddOrRefreshAccountAsync: thêm/cập nhật xong account {id}.", accountId);
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                MarkNotReady(accountId);
                _logger.LogError("AddOrRefreshAccountAsync: lỗi xử lý account {id}.", accountId);
                return false;
            }
        }

        public async Task<bool> CloseBrowserIfNotReadyAsync(int accountId, bool deleteProfile = false)
        {
            // Nếu đang READY thì không đụng
            if (_readyAccounts.ContainsKey(accountId))
                return false;

            if (_browsers.TryGetValue(accountId, out var browser))
            {
                if (_accountGates.TryGetValue(accountId, out var gate))
                    await gate.WaitAsync();

                try
                {
                    try
                    {
                        if (browser != null && !browser.IsClosed)
                            await browser.CloseAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "CloseBrowserIfNotReady: lỗi đóng browser account {id}", accountId);
                    }
                    finally
                    {
                        _browsers.TryRemove(accountId, out _);
                        _accountGates.TryRemove(accountId, out _);
                        MarkNotReady(accountId);
                    }

                    if (deleteProfile)
                    {
                        var dir = ProfileDirFor(accountId);
                        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                        catch (Exception exDel)
                        {
                            _logger.LogWarning(exDel, "CloseBrowserIfNotReady: không thể xoá profile {dir} của account {id}", dir, accountId);
                        }
                    }

                    _logger.LogInformation("CloseBrowserIfNotReady: đã dọn account {id}.", accountId);
                    return true;
                }
                finally
                {
                    if (_accountGates.TryGetValue(accountId, out var g))
                    {
                        try { g.Release(); } catch { }
                    }
                }
            }

            // Không có browser để đóng
            return false;
        }




        // ======= Dispose =======
        public async ValueTask DisposeAsync()
        {
            foreach (var kv in _browsers.ToArray())
            {
                try
                {
                    if (kv.Value != null && !kv.Value.IsClosed)
                        await kv.Value.CloseAsync();
                }
                catch { }
            }
            _browsers.Clear();
        }
    }
}
