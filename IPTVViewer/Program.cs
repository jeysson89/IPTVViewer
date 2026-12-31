using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace IPTVViewer
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // На .NET Framework зависимости LibVLCSharp вшиты в exe-ресурсы
            // и грузятся из памяти. Самодостаточные сборки (net6) получают их
            // обычным способом — загрузчик там не нужен.
            if (Environment.Version.Major == 4)
                DepsLoader.Register();

            AppDomain.CurrentDomain.UnhandledException += (s, e) => LogError(e.ExceptionObject as Exception);            Application.ThreadException += (s, e) => LogError(e.Exception);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args != null && Array.IndexOf(args, "--check-updates") >= 0)
            {
                RunUpdateCheck(args);
                return;
            }

            if (args != null && Array.IndexOf(args, "--portal-test") >= 0)
            {
                RunPortalTest(args);
                return;
            }

            if (args != null && Array.IndexOf(args, "--epg-test") >= 0)
            {
                RunEpgTest();
                return;
            }

            // Один плеер на пользователя: повторный запуск активирует
            // уже открытое окно вместо второго экземпляра.
            // Флаг --restarted ставит автообновление: старый процесс ещё
            // завершается, поэтому проверку пропускаем.
            bool restarted = args != null && Array.IndexOf(args, "--restarted") >= 0;
            if (!restarted && !TryAcquireSingleInstance())
            {
                return;
            }

            CleanupOldExecutable();

            try
            {
                var startupSettings = SettingsManager.Load();
                Theme.SetMode(startupSettings.LightTheme);

                // Распаковка VLC из единого exe — заранее, пока показывается заставка.
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { VlcLocator.Ensure(SettingsManager.DataDir); } catch { }
                });

                using (var splash = new SplashForm())
                {
                    Application.Run(splash);
                }

                Application.Run(new MainForm());

                // Форма закрыта; даём фоновому потоку выключения VLC
                // до 1,5 секунды на аккуратную остановку, затем выходим.
                WaitForVlcShutdown(1500);
            }
            catch (Exception ex)
            {
                LogError(ex);
                MessageBox.Show("Критическая ошибка:\n" + ex.Message + "\n\nЛог: " + LogPath,
                    "IPTV Newline", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ===== Один экземпляр плеера =====

        private const string InstanceMutexName = @"Local\IPTVNewline.SingleInstance";
        private const int SW_RESTORE = 9;
        private static System.Threading.Mutex _instanceMutex;

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>
        /// Захватывает мьютекс единственного экземпляра. Если плеер уже
        /// запущен — активирует его окно и показывает уведомление.
        /// </summary>
        private static bool TryAcquireSingleInstance()
        {
            bool created;
            try
            {
                _instanceMutex = new System.Threading.Mutex(true, InstanceMutexName, out created);
            }
            catch
            {
                // Не смогли создать мьютекс — не мешаем запуску.
                return true;
            }

            if (created) return true;

            ActivateRunningInstance();

            MessageBox.Show(
                "IPTV Newline уже запущен.\n\n" +
                "Запуск двух плееров невозможен — открыто уже работающее окно.",
                "IPTV Newline", MessageBoxButtons.OK, MessageBoxIcon.Information);

            return false;
        }

        private static void ActivateRunningInstance()
        {
            try
            {
                var name = Process.GetCurrentProcess().ProcessName;
                var deadline = DateTime.UtcNow.AddSeconds(4);

                while (DateTime.UtcNow < deadline)
                {
                    Process target = null;
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            if (p.Id == Process.GetCurrentProcess().Id) continue;
                            if (p.MainWindowHandle == IntPtr.Zero) continue;
                            target = p;
                            break;
                        }
                        catch { }
                    }

                    if (target != null)
                    {
                        ShowWindowAsync(target.MainWindowHandle, SW_RESTORE);
                        SetForegroundWindow(target.MainWindowHandle);
                        return;
                    }

                    System.Threading.Thread.Sleep(200);
                }
            }
            catch { }
        }

        private static readonly System.Threading.ManualResetEventSlim _vlcShutdownDone =
            new System.Threading.ManualResetEventSlim(false);

        /// <summary>Фоновый поток выключения VLC отчитается о завершении.</summary>
        public static void SignalVlcShutdownDone()
        {
            try { _vlcShutdownDone.Set(); } catch { }
        }

        /// <summary>Ждать завершения выключения VLC не дольше указанного времени.</summary>
        public static void WaitForVlcShutdown(int milliseconds)
        {
            try { _vlcShutdownDone.Wait(milliseconds); } catch { }
        }

        /// <summary>
        /// После самообновления работающий exe переименовывается в *.old —
        /// удаляем файл-остаток, когда старый процесс с ним закончит.
        /// </summary>
        private static void CleanupOldExecutable()
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                // старый процесс может завершаться дольше минуты — пробуем до 5 минут
                for (int i = 0; i < 150; i++)
                {
                    try
                    {
                        var old = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName + ".old";
                        if (!File.Exists(old)) return;
                        File.Delete(old);
                        return;
                    }
                    catch
                    {
                        System.Threading.Thread.Sleep(2000);
                    }
                }
            });
        }

        private static void RunPortalTest(string[] args)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var url = "https://newline.iptvportal.ru/";
                var settings = SettingsManager.Load();
                if (settings.SourceUrls != null && settings.SourceUrls.Count > 0)
                    url = settings.SourceUrls[0];

                for (int i = 0; i < args.Length - 1; i++)
                    if (args[i] == "--url") url = args[i + 1];

                sb.AppendLine("portal=" + url);
                var logPath = Path.Combine(SettingsManager.DataDir, "portaltest.log");
                Action<string> step = msg =>
                {
                    sb.AppendLine(msg);
                    try { Directory.CreateDirectory(SettingsManager.DataDir); File.WriteAllText(logPath, sb.ToString()); } catch { }
                };
                step("start");

                var watch = System.Diagnostics.Stopwatch.StartNew();
                var result = PortalClient.Load(url, step);
                watch.Stop();

                sb.AppendLine("elapsedMs=" + watch.ElapsedMilliseconds);
                sb.AppendLine("error=" + (result.Error ?? ""));
                sb.AppendLine("channels=" + result.Channels.Count);
                sb.AppendLine("categories=" + (result.Categories != null ? result.Categories.Count : 0));
                sb.AppendLine("groupIds=" + string.Join(",", result.Channels
                    .Select(c => c.GroupId)
                    .Distinct()
                    .Take(30)));
                sb.AppendLine("withLogo=" + result.Channels.Count(c => !string.IsNullOrWhiteSpace(c.Logo)) +
                    "/" + result.Channels.Count);
                foreach (var ch in result.Channels.Where(c => !string.IsNullOrWhiteSpace(c.Logo)).Take(5))
                    sb.AppendLine("  logo " + ch.Name + " = " + ch.Logo);
                if (result.Categories != null)
                {
                    foreach (var cat in result.Categories)
                        sb.AppendLine("  cat " + cat.Id + " = " + cat.Title);
                }

                int shown = 0;
                foreach (var ch in result.Channels)
                {
                    if (shown < 8)
                    {
                        sb.AppendLine("  " + ch.Name + " -> " + ch.Url);
                        shown++;
                    }
                }

                if (result.Epg != null)
                {
                    sb.AppendLine("epgEmpty=" + result.Epg.IsEmpty);
                    if (!result.Epg.IsEmpty)
                    {
                        var ch0 = result.Channels.FirstOrDefault();
                        var now = result.Epg.GetCurrent(ch0, DateTime.Now);
                        sb.AppendLine("epgNow=" + (now != null ? now.Title + " " + now.TimeRange : ""));

                        int withNow = 0;
                        foreach (var ch in result.Channels)
                            if (result.Epg.GetCurrent(ch, DateTime.Now) != null) withNow++;
                        sb.AppendLine("channelsWithNow=" + withNow + "/" + result.Channels.Count);

                        // пара примеров с программой
                        int shownEpg = 0;
                        foreach (var ch in result.Channels)
                        {
                            var cur = result.Epg.GetCurrent(ch, DateTime.Now);
                            if (cur != null && shownEpg < 5)
                            {
                                sb.AppendLine("  epg: " + ch.Name + " [id=" + ch.TvgId + "] " +
                                              cur.Title + " " + cur.TimeRange);
                                shownEpg++;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("exception=" + ex.Message);
            }

            Directory.CreateDirectory(SettingsManager.DataDir);
            File.WriteAllText(Path.Combine(SettingsManager.DataDir, "portaltest.log"), sb.ToString());
            Console.WriteLine(sb.ToString());
        }

        private static void RunEpgTest()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var settings = SettingsManager.Load();
                var url = settings.SourceUrls != null && settings.SourceUrls.Count > settings.SelectedSourceIndex
                    ? settings.SourceUrls[settings.SelectedSourceIndex]
                    : null;

                sb.AppendLine("source=" + url);

                var playlist = PlaylistLoader.Load(url);
                sb.AppendLine("channels=" + playlist.Channels.Count);
                sb.AppendLine("epgUrl=" + (playlist.EpgUrl ?? ""));

                var watch = System.Diagnostics.Stopwatch.StartNew();
                string epgError;
                bool usedStaleCache;
                var epg = EpgLoader.Load(playlist.EpgUrl, playlist.Channels, out epgError, out usedStaleCache);
                watch.Stop();

                sb.AppendLine("elapsedMs=" + watch.ElapsedMilliseconds);
                sb.AppendLine("empty=" + epg.IsEmpty);
                sb.AppendLine("usedStaleCache=" + usedStaleCache);
                sb.AppendLine("epgError=" + (epgError ?? ""));

                int total = 0, withCurrent = 0;
                foreach (var ch in playlist.Channels)
                {
                    var programs = epg.GetPrograms(ch);
                    total += programs.Count;
                    var current = epg.GetCurrent(ch, DateTime.Now);
                    if (current != null)
                    {
                        withCurrent++;
                        if (withCurrent <= 10)
                            sb.AppendLine("now: " + ch.Name + " -> " + current.Title + " " + current.TimeRange);
                    }
                }

                sb.AppendLine("programs=" + total);
                sb.AppendLine("channelsWithCurrent=" + withCurrent);
            }
            catch (Exception ex)
            {
                sb.AppendLine("error=" + ex);
            }

            Directory.CreateDirectory(SettingsManager.DataDir);
            File.WriteAllText(Path.Combine(SettingsManager.DataDir, "epgtest.log"), sb.ToString());
            Console.WriteLine(sb.ToString());
        }

        private static void RunUpdateCheck(string[] args)
        {
            try
            {
                var settings = SettingsManager.Load();
                var repo = settings.UpdateRepo;
                var current = UpdateChecker.CurrentVersion;

                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (args[i] == "--repo") repo = args[i + 1];
                    else if (args[i] == "--current") current = args[i + 1];
                }

                var info = UpdateChecker.Check(repo, current);
                var asset = info.PreferredAsset;

                var text =
                    "repo=" + UpdateChecker.NormalizeRepo(repo) + "\r\n" +
                    "current=" + info.CurrentVersion + "\r\n" +
                    "latest=" + (info.LatestVersion ?? "") + "\r\n" +
                    "hasUpdate=" + info.HasUpdate + "\r\n" +
                    "tag=" + (info.TagName ?? "") + "\r\n" +
                    "releaseUrl=" + (info.ReleaseUrl ?? "") + "\r\n" +
                    "asset=" + (asset != null ? asset.Name : "") + "\r\n" +
                    "assetSize=" + (asset != null ? asset.Size.ToString() : "0") + "\r\n" +
                    "error=" + (info.Error ?? "");

                Directory.CreateDirectory(SettingsManager.DataDir);
                File.WriteAllText(Path.Combine(SettingsManager.DataDir, "updatecheck.log"), text);
                Console.WriteLine(text);
            }
            catch (Exception ex)
            {
                LogError(ex);
            }
        }

        private static string LogPath
        {
            get
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IPTVViewer");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "crash.log");
            }
        }

        private static void LogError(Exception ex)
        {
            try
            {
                File.AppendAllText(LogPath,
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "]\r\n" +
                    (ex == null ? "Unknown error" : ex.ToString()) + "\r\n\r\n");
            }
            catch { }
        }
    }
}
