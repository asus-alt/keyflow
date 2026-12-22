// Program.cs -- entry point: CLI modes (--selftest/--tune/--decide) and the tray application.
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace KeyFlow
{
    internal static class Program
    {
        private const string MutexName = "Local\\KeyFlowPrototype.SingleInstance";
        private const string ProductName = "KeyFlow";

        [STAThread]
        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); }
            catch { }

            bool selftest = false;
            bool tune = false;
            bool forceActive = false;
            bool forceMonitor = false;
            bool silent = false;
            bool quit = false;
            string modelPath = null;
            string configPath = null;
            string testDataDir = null;
            string corpusPath = null;
            string decideText = null;
            string decideLayout = "en";
            string defaultConfigPath = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--selftest") { selftest = true; }
                else if (a == "--tune") { tune = true; }
                else if (a == "--active") { forceActive = true; }
                else if (a == "--monitor") { forceMonitor = true; }
                else if (a == "--silent") { silent = true; }
                else if (a == "--quit") { quit = true; }
                else if (a == "--model" && i + 1 < args.Length) { modelPath = args[++i]; }
                else if (a == "--config" && i + 1 < args.Length) { configPath = args[++i]; }
                else if (a == "--testdata" && i + 1 < args.Length) { testDataDir = args[++i]; }
                else if (a == "--corpus" && i + 1 < args.Length) { corpusPath = args[++i]; }
                else if (a == "--decide" && i + 1 < args.Length) { decideText = args[++i]; }
                else if (a == "--layout" && i + 1 < args.Length) { decideLayout = args[++i]; }
                else if (a == "--write-default-config" && i + 1 < args.Length) { defaultConfigPath = args[++i]; }
                else if (a == "--help" || a == "-h" || a == "/?") { PrintHelp(); return 0; }
                else
                {
                    Console.Error.WriteLine("Unknown argument: " + a);
                    PrintHelp();
                    return 2;
                }
            }

            if (quit)
            {
                IntPtr hwnd = Native.FindWindow(null, "KeyFlowHotkeyWindow");
                if (hwnd == IntPtr.Zero)
                {
                    Console.WriteLine("KeyFlow is not running (no KeyFlowHotkeyWindow found).");
                    return 3;
                }
                Native.PostMessage(hwnd, (uint)Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                Console.WriteLine("Sent a graceful shutdown request to the running KeyFlow instance.");
                return 0;
            }

            if (!string.IsNullOrEmpty(configPath))
            {
                AppConfig.ConfigFilePath = Path.GetFullPath(configPath);
                Console.WriteLine("Using config file: " + AppConfig.EffectiveConfigPath);
            }

            // v0.15: build.ps1 -Package uses this to write the default config template of the release.
            if (defaultConfigPath != null)
            {
                try
                {
                    string full = Path.GetFullPath(defaultConfigPath);
                    new AppConfig().Save(full);
                    Console.WriteLine("Default config written: " + full);
                    return 0;
                }
                catch (Exception ex) { Console.Error.WriteLine("cannot write the default config: " + ex.Message); return 1; }
            }

            string resolvedModel = AppConfig.ResolveModelPath(modelPath);
            string resolvedTestData = testDataDir != null ? testDataDir : AppConfig.ResolveTestDataDir();

            try
            {
                if (selftest) return SelfTest.Run(resolvedModel, resolvedTestData);
                if (tune)
                {
                    string dev = corpusPath != null ? corpusPath : Path.Combine(resolvedTestData, "corpus_dev.tsv");
                    return SelfTest.Tune(resolvedModel, dev, resolvedTestData);
                }
                if (decideText != null) return SelfTest.Decide(resolvedModel, decideText, decideLayout);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FATAL: " + ex.ToString());
                return 1;
            }

            // ---------------- tray application ----------------
            bool elevated = Native.IsProcessElevated();
            bool createdNew;
            Mutex mutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew && elevated)
            {
                // An elevated copy can close a lower-integrity instance: UIPI allows
                // window messages from High IL to Medium IL, not the other way round.
                IntPtr other = Native.FindWindow(null, "KeyFlowHotkeyWindow");
                if (other != IntPtr.Zero)
                {
                    Console.WriteLine("Elevated start: closing the running KeyFlow instance...");
                    Native.PostMessage(other, (uint)Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(1200);
                }
                try { mutex.Dispose(); } catch { }
                mutex = new Mutex(true, MutexName, out createdNew);
            }
            if (!createdNew)
            {
                string hint = elevated
                    ? "KeyFlow is already running and could not be closed automatically (another elevated instance?)."
                    : "KeyFlow is already running (see the notification area). An elevated instance can only be closed from an elevated console (bin\\KeyFlow.exe --quit) or via its tray menu.";
                Console.Error.WriteLine(hint);
                if (!silent)
                {
                    MessageBox.Show(hint, ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return 3;
            }

            AppConfig config;
            try
            {
                config = AppConfig.Load(AppConfig.EffectiveConfigPath);
                if (!File.Exists(AppConfig.EffectiveConfigPath)) config.Save(AppConfig.EffectiveConfigPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show("KeyFlow config is unreadable, defaults will be used:\r\n" + ex.Message,
                    ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                config = new AppConfig();
            }
            if (forceActive) config.Mode = AppConfig.ModeActive;
            if (forceMonitor) config.Mode = AppConfig.ModeMonitor;
            // --silent is a compatibility no-op: KeyFlow.exe is a GUI (winexe) binary and
            // never shows a console window. The flag only suppresses the duplicate-instance
            // dialog and is accepted so old shortcuts keep working.
            config.Normalize();
            if (config.WasMigrated)
            {
                // old schema: write the current keys with their (possibly migrated) values
                config.Version = AppConfig.SchemaVersion;
                config.WasMigrated = false;
                try
                {
                    config.Save(AppConfig.EffectiveConfigPath);
                    Logger.Write("config migrated to schema v" + AppConfig.SchemaVersion + ": " + AppConfig.EffectiveConfigPath);
                }
                catch (Exception ex) { Logger.Error("config-migrate", ex); }
            }
            Logger.Init(AppConfig.LogPathValue, config.LogDecisions);
            Logger.RedactText = config.RedactText;   // v0.15: quoted words never reach the file in clear
            Logger.Write("---- KeyFlow starting, argv=" + string.Join(" ", args) + " mode=" + config.Mode
                         + " enabled=" + config.Enabled + " elevated=" + elevated);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                Logger.Error("ui-thread", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                Logger.Error("unhandled", e.ExceptionObject as Exception);
            };

            ModelSet models;
            try
            {
                models = ModelSet.Load(resolvedModel);
            }
            catch (Exception ex)
            {
                Logger.Error("model-load", ex);
                MessageBox.Show("Cannot load the language model:\r\n" + ex.Message + "\r\n\r\nRun tools/model/train.py or pass --model <path>.",
                    ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 4;
            }
            Logger.Write("model loaded: " + models.Path + " (" + models.FileBytes + " bytes)");

            Detector detector = new Detector(models, DetectorOptions.FromConfig(config));
            TrayApp app = new TrayApp(config, detector, models);
            Application.Run(app);

            try { mutex.ReleaseMutex(); } catch { }
            mutex.Dispose();
            return 0;
        }

        private static void PrintHelp()
        {
            Console.WriteLine(ProductName + " " + AppInfo.Version + " -- keyboard layout auto-switcher prototype (.NET Framework 4.8)");
            Console.WriteLine();
            Console.WriteLine("Two binaries are built from the same sources:");
            Console.WriteLine("  KeyFlow.exe       GUI/tray app (winexe): NO console window; config.json mode");
            Console.WriteLine("  KeyFlow-cli.exe   console app (exe): --selftest/--tune/--decide/--help print to stdout");
            Console.WriteLine();
            Console.WriteLine("Usage (tray):");
            Console.WriteLine("  KeyFlow.exe                 start in tray; mode comes from config.json (default: monitor)");
            Console.WriteLine("  KeyFlow.exe --active        start in ACTIVE mode (experimental, sends input)");
            Console.WriteLine("  KeyFlow.exe --monitor       start in monitor mode (safe, never sends input)");
            Console.WriteLine("  KeyFlow.exe --silent        compatibility no-op: accepted by old shortcuts; the GUI");
            Console.WriteLine("                              binary never has a console window (suppresses only the");
            Console.WriteLine("                              duplicate-instance dialog)");
            Console.WriteLine("  KeyFlow.exe --quit          ask the running instance to shut down gracefully");
            Console.WriteLine("  KeyFlow-cli.exe --selftest  run layout/detector/config self-tests, exit 0/1");
            Console.WriteLine("  KeyFlow-cli.exe --tune      tune detection margins on corpus_dev.tsv");
            Console.WriteLine("  KeyFlow-cli.exe --decide TEXT --layout en|ru");
            Console.WriteLine("                              print the detector decision for one typed word");
            Console.WriteLine("  (the same flags work on KeyFlow.exe, but their stdout is not shown in a GUI app)");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  --model PATH                language model file (default: ../model/model.bin[.gz])");
            Console.WriteLine("  --config PATH               use an alternative config file (default: %APPDATA%\\KeyFlow\\config.json)");
            Console.WriteLine("  --testdata DIR              directory with the *.tsv test corpora");
            Console.WriteLine("  --corpus PATH               alternative dev corpus for --tune");
            Console.WriteLine("  --write-default-config PATH write a fresh default config (schema v" + AppConfig.SchemaVersion + ") and exit");
            Console.WriteLine();
            Console.WriteLine("Hotkeys (defaults, editable in Settings):");
            Console.WriteLine("  Ctrl+Shift+1   convert last segment (same as double Left Shift)");
            Console.WriteLine("  Ctrl+Shift+2   convert selection (clipboard)");
            Console.WriteLine("  Ctrl+Shift+3   add the selected word (or the last word) to the user dictionary");
            Console.WriteLine("  Ctrl+Shift+4   cycle the case of the selection: Title -> UPPER -> lower");
            Console.WriteLine();
            Console.WriteLine("Elevated applications (Task Manager, admin consoles) need KeyFlow to run");
            Console.WriteLine("as administrator because of UIPI: use run-active-admin.cmd (UAC prompt once).");
            Console.WriteLine("Admin autostart without logon UAC: install-autostart-admin.cmd /");
            Console.WriteLine("uninstall-autostart-admin.cmd (Task Scheduler, /RL HIGHEST /SC ONLOGON).");
            Console.WriteLine();
            Console.WriteLine("Feature summary (v" + AppInfo.Version + ", GUI binary has no console output):");
            Console.WriteLine("  UI Automation context (v0.9): the polling timer publishes a cached snapshot of");
            Console.WriteLine("  the focused control; the keyboard hook NEVER calls UIA (a UIA call can block).");
            Console.WriteLine("  A password field is never buffered/converted (uiaGating=password, default);");
            Console.WriteLine("  uiaGating=full additionally protects non-editable controls (buttons, lists);");
            Console.WriteLine("  uiaGating=off never calls the probe; uiaEnabled is the master switch.");
            Console.WriteLine("  UIA runs on a separate MTA thread with a hard 80 ms timeout (uiaTimeoutMs) and");
            Console.WriteLine("  a ~300 ms cache. If UIA cannot describe the focused control (many apps, e.g.");
            Console.WriteLine("  LibreOffice Writer), Available=false and KeyFlow behaves exactly as in 0.8.1.");
            Console.WriteLine("  Schema v7 adds uiaEnabled/uiaGating/uiaTimeoutMs with safe defaults.");
            Console.WriteLine("  Word forms (v0.11): userWords/learnedWords are matched by STEM as well as");
            Console.WriteLine("  exactly (Snowball Russian + Porter English, src/Stemmer.cs), so adding");
            Console.WriteLine("  'Ivan' also protects 'Ivana/Ivanu/Ivanom' and 'swift' protects 'swifts'.");
            Console.WriteLine("  Single letters and digit-only entries are still matched exactly. Stems are");
            Console.WriteLine("  computed on the fly and warmed by Detector.SyncFromConfig().");
            Console.WriteLine("  Stuck Shift (v0.11): a word like 'SLovo' (exactly two uppercase letters and");
            Console.WriteLine("  a lower-case tail) is reprinted as 'Slovo' on a terminator when 'slovo' is");
            Console.WriteLine("  a known word of the current layout (config: fixStuckShift, default true).");
            Console.WriteLine("  All-caps abbreviations, 'Hello' and CamelCase are never touched.");
            Console.WriteLine("  Manual toggle pin (v0.11): after double Left Shift the toggled text is");
            Console.WriteLine("  protected for 10 s; the next terminator (e.g. Enter) skips the automatic");
            Console.WriteLine("  conversion (log: pinned-by-user) instead of converting the word back.");
            Console.WriteLine("  Add word (v0.11): Ctrl+Shift+3 takes the selected text (Ctrl+C with the");
            Console.WriteLine("  clipboard restored) or the last completed word, stores it lower-case in");
            Console.WriteLine("  userWords and saves the config. Schema v9 adds fixStuckShift/hotkeyAddWord.");
            Console.WriteLine("  Cycle case (v0.12): Ctrl+Shift+4 cycles the SELECTED text through");
            Console.WriteLine("  Title -> UPPER -> lower (letters only; Ctrl+C/Ctrl+V with the clipboard");
            Console.WriteLine("  restored; the keyboard layout is never switched).");
            Console.WriteLine("  Substitutions (v0.12): enabled rules 'trigger = replacement' fire on a");
            Console.WriteLine("  terminator and replace the typed word with a multi-line template; the");
            Console.WriteLine("  '|' marker (configurable) places the caret and Left arrows move it back.");
            Console.WriteLine("  An explicit template always wins over the stuck-Shift fix and the layout");
            Console.WriteLine("  conversion. Schema v10 adds hotkeyCycleCase/substitutionsEnabled/");
            Console.WriteLine("  substitutions[]/substitutionMarker.");
            Console.WriteLine("  User dictionary (v0.8): config userWords[] are never auto-converted (names,");
            Console.WriteLine("  brands, abbreviations; Settings -> User dictionary, one per line). If the CONVERTED");
            Console.WriteLine("  form is a user word and the typed one is not, the word IS converted.");
            Console.WriteLine("  Learning (v0.8): learningEnabled (default true) -- undoing an auto-correction");
            Console.WriteLine("  with double Left Shift within 10 s remembers the typed word in learnedWords[]");
            Console.WriteLine("  (log: \"learned: '<word>' will not be auto-converted again\"); review/clear it in");
            Console.WriteLine("  Settings. userWords/learnedWords are normalized to lowercase and trimmed.");
            Console.WriteLine("  Short words (v0.8): 2-3 letter words are converted only on dictionary evidence");
            Console.WriteLine("  (typed not a word of its layout AND converted a word of the other layout);");
            Console.WriteLine("  ambiguous short words still go through the calibrated thresholds.");
            Console.WriteLine("  Double LEFT Shift = convert the last typed segment to the other layout, at any");
            Console.WriteLine("  moment: current incomplete word, the last word + separator, or even a single");
            Console.WriteLine("  punctuation sign (& in EN <-> ? in RU). Pressing it again toggles back.");
            Console.WriteLine("  ACTIVE mode sends input; MONITOR only logs. Config: doubleShiftConvertEnabled,");
            Console.WriteLine("  doubleShiftWindowMs, segmentConvertTimeoutMs.");
            Console.WriteLine("  Pause (v0.5): tray item 'Pause KeyFlow (suspends hook)' fully unloads the hook.");
            Console.WriteLine("  While a game is in focus the hook is unloaded automatically and restored on exit");
            Console.WriteLine("  (config: pauseHookInGames, pauseHookInGamesPollMs, manualPaused). No driver, no");
            Console.WriteLine("  injection into the game process, no memory reading, no network - but no anti-cheat");
            Console.WriteLine("  guarantees either: it only lowers the profile. Pause/exit before ranked games.");
            Console.WriteLine("  Games: game windows/launchers/anti-cheat are auto-detected and never auto-corrected");
            Console.WriteLine("        (config: gameAutoDetect, gameFullscreenHeuristic, gameProcesses, browserWhitelist;");
            Console.WriteLine("        tray menu: Games -> Add current app as game).");
            Console.WriteLine();
            Console.WriteLine("Safety: the default mode is MONITOR: the keyboard hook only buffers characters and");
            Console.WriteLine("logs what it *would* do. Input synthesis is only enabled in ACTIVE mode, which is");
            Console.WriteLine("chosen explicitly (--active flag or the tray menu) and can be switched off at any time.");
        }
    }
}