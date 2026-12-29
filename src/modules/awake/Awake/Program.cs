// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Awake.Core;
using Awake.Core.Models;
using Awake.Core.Native;
using Awake.Core.Native.Kernel32;
using Awake.Core.Native.Ntdll;
using Awake.Core.Native.Powrprof;
using Awake.Properties;
using Awake.Telemetry;
using ManagedCommon;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.PowerToys.Telemetry;
using Microsoft.PowerToys.Telemetry.Events;

namespace Awake
{
    internal static unsafe class Program
    {
        // A program that writes the settings file causes several notifications. The file is read
        // when it has been left alone for this long.
        private const uint SettingsChangeDelayMilliseconds = 25;

        // How long the handler of a console event gives Awake to exit before it lets Windows
        // deal with the event.
        private const uint ConsoleExitTimeoutMilliseconds = 10_000;

        // How long an Awake that starts waits for one that is there already to leave.
        private const uint InstanceHandoverMilliseconds = 250;

        private static readonly JsonSerializerOptions _serializerOptions = new() { IncludeFields = true };
        private static readonly ETWTrace _etwTrace = new();

        private static FileSystemWatcher? _watcher;
        private static SettingsUtils? _settingsUtils;

        private static nint _instanceMutex;
        private static bool _instanceMutexOwned;
        private static nint _exitEvent;

        // The process Awake exits with, when it is bound to one.
        private static nint _boundProcess;
        private static uint _boundProcessId;
        private static string? _boundBy;

        private static bool _startedFromPowerToys;

        private static SystemPowerCapabilities _powerCapabilities;

        private static int Main(string[] args)
        {
            Logger.InitializeLogger(Path.Combine("\\", Core.Constants.AppName, "Logs"));

            var rootCommand = BuildRootCommand();

            Bridge.AttachConsole(Core.Native.Constants.ATTACH_PARENT_PROCESS);

            var parseResult = rootCommand.Parse(args);

            if (parseResult.Tokens.Any(t => t.Value.ToLowerInvariant() is "--help" or "-h" or "-?"))
            {
                // Print help and exit.
                return parseResult.Invoke();
            }

            if (parseResult.Errors.Count > 0)
            {
                // Shows errors and returns non-zero.
                LogCLITelemetry(successful: false);
                return parseResult.Invoke();
            }

            if (parseResult.Action != rootCommand.Action)
            {
                return parseResult.Invoke();
            }

            bool instantiated = AcquireInstanceMutex();
            if (instantiated)
            {
                // This is the Awake that runs. It listens for the request to exit before it does
                // anything else, so that the time in which a request goes unheard is as short as
                // starting a process allows.
                ListenForExitRequest();
            }

            _settingsUtils = SettingsUtils.Default;

            try
            {
                string appLanguage = LanguageHelper.LoadLanguage();
                if (!string.IsNullOrEmpty(appLanguage))
                {
                    Thread.CurrentThread.CurrentUICulture = new CultureInfo(appLanguage);
                }
            }
            catch (CultureNotFoundException ex)
            {
                Logger.LogError("CultureNotFoundException: " + ex.Message);
            }

            AppDomain.CurrentDomain.UnhandledException += AwakeUnhandledExceptionCatcher;

            if (!TrayHelper.CreateWindow())
            {
                Exit(Resources.AWAKE_EXIT_MESSAGE, 1);
                return 1;
            }

            TrayHelper.SetShellIcon(Core.Constants.FullAppName, TrayHelper.DefaultAwakeIcon);

            if (!instantiated)
            {
                // Awake is already running - there is no need for us to process
                // anything further
                LogCLITelemetry(successful: false);
                Exit(Core.Constants.AppName + " is already running! Exiting the application.", 1);
                return 1;
            }
            else
            {
                if (PowerToys.GPOWrapper.GPOWrapper.GetConfiguredAwakeEnabledValue() == PowerToys.GPOWrapper.GpoRuleConfigured.Disabled)
                {
                    LogCLITelemetry(successful: false);
                    Exit("PowerToys.Awake tried to start with a group policy setting that disables the tool. Please contact your system administrator.", 1);
                    return 1;
                }
                else
                {
                    Logger.LogInfo($"Launching {Core.Constants.AppName}...");
                    Logger.LogInfo(FileVersionInfo.GetVersionInfo(Assembly.GetExecutingAssembly().Location).FileVersion);
                    Logger.LogInfo($"Build: {Core.Constants.BuildId}");
                    Logger.LogInfo($"OS: {Environment.OSVersion}");
                    Logger.LogInfo($"OS Build: {Manager.GetOperatingSystemBuild()}");

                    // To make it easier to diagnose future issues, let's get the
                    // system power capabilities and aggregate them in the log.
                    Bridge.GetPwrCapabilities(out _powerCapabilities);
                    Logger.LogInfo(JsonSerializer.Serialize(_powerCapabilities, _serializerOptions));

                    var result = parseResult.Invoke();
                    LogCLITelemetry(successful: result == 0);

                    // From here on Awake is a single thread in a message loop. It runs when
                    // something happens and not otherwise.
                    TrayHelper.RunMessageLoop();

                    // The window is gone, and not because Awake closed it.
                    Exit(Resources.AWAKE_EXIT_MESSAGE, Environment.ExitCode);
                    return Environment.ExitCode;
                }
            }
        }

        private static RootCommand BuildRootCommand()
        {
            Logger.LogInfo("Parsing parameters...");

            Option<bool> configOption = new("--use-pt-config", "-c")
            {
                Description = Resources.AWAKE_CMD_HELP_CONFIG_OPTION,
                DefaultValueFactory = _ => false,
                Arity = ArgumentArity.ZeroOrOne,
                Required = false,
            };

            Option<bool> displayOption = new("--display-on", "-d")
            {
                Description = Resources.AWAKE_CMD_HELP_DISPLAY_OPTION,
                DefaultValueFactory = _ => false,
                Arity = ArgumentArity.ZeroOrOne,
                Required = false,
            };

            Option<uint> timeOption = new("--time-limit", "-t")
            {
                Description = Resources.AWAKE_CMD_HELP_TIME_OPTION,
                DefaultValueFactory = _ => 0,
                Arity = ArgumentArity.ExactlyOne,
                Required = false,
            };

            Option<int> pidOption = new("--pid", "-p")
            {
                Description = Resources.AWAKE_CMD_HELP_PID_OPTION,
                DefaultValueFactory = _ => 0,
                Arity = ArgumentArity.ZeroOrOne,
                Required = false,
            };

            Option<string> expireAtOption = new("--expire-at", "-e")
            {
                Description = Resources.AWAKE_CMD_HELP_EXPIRE_AT_OPTION,
                DefaultValueFactory = _ => string.Empty,
                Arity = ArgumentArity.ZeroOrOne,
                Required = false,
            };

            Option<bool> parentPidOption = new("--use-parent-pid", "-u")
            {
                Description = Resources.AWAKE_CMD_PARENT_PID_OPTION,
                DefaultValueFactory = _ => false,
                Arity = ArgumentArity.ZeroOrOne,
                Required = false,
            };

            timeOption.Validators.Add(result =>
            {
                if (result.Tokens.Count != 0 && !uint.TryParse(result.Tokens[0].Value, out _))
                {
                    string errorMessage = $"Interval in --time-limit could not be parsed correctly. Check that the value is valid and doesn't exceed 4,294,967,295. Value used: {result.Tokens[0].Value}.";
                    Logger.LogError(errorMessage);
                    result.AddError(errorMessage);
                }
            });

            pidOption.Validators.Add(result =>
            {
                if (result.Tokens.Count != 0 && !int.TryParse(result.Tokens[0].Value, out _))
                {
                    string errorMessage = $"PID value in --pid could not be parsed correctly. Check that the value is valid and falls within the boundaries of Windows PID process limits. Value used: {result.Tokens[0].Value}.";
                    Logger.LogError(errorMessage);
                    result.AddError(errorMessage);
                }
            });

            expireAtOption.Validators.Add(result =>
            {
                if (result.Tokens.Count != 0 && !DateTimeOffset.TryParse(result.Tokens[0].Value, out _))
                {
                    string errorMessage = $"Date and time value in --expire-at could not be parsed correctly. Check that the value is valid date and time. Refer to https://aka.ms/powertoys/awake for format examples. Value used: {result.Tokens[0].Value}.";
                    Logger.LogError(errorMessage);
                    result.AddError(errorMessage);
                }
            });

            RootCommand? rootCommand =
            [
                configOption,
                displayOption,
                timeOption,
                pidOption,
                expireAtOption,
                parentPidOption,
            ];

            rootCommand.Description = Core.Constants.AppName;
            rootCommand.SetAction(parseResult => HandleCommandLineArguments(
                parseResult.GetValue(configOption),
                parseResult.GetValue(displayOption),
                parseResult.GetValue(timeOption),
                parseResult.GetValue(pidOption),
                parseResult.GetValue(expireAtOption) ?? string.Empty,
                parseResult.GetValue(parentPidOption)));

            return rootCommand;
        }

        private static void LogCLITelemetry(bool successful)
        {
            try
            {
                PowerToysTelemetry.Log.WriteEvent(new AwakeCLICommandEvent
                {
                    CommandName = "awake",
                    Successful = successful,
                });
            }
            catch (Exception ex)
            {
                Logger.LogError($"Failed to log CLI telemetry: {ex.Message}");
            }
        }

        private static void AwakeUnhandledExceptionCatcher(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception exception)
            {
                Logger.LogError(exception.ToString());
                Logger.LogError(exception.StackTrace);
            }
        }

        /// <summary>
        /// Logs why Awake exits and exits.
        /// </summary>
        [DoesNotReturn]
        internal static void Exit(string message, int exitCode)
        {
            _etwTrace?.Dispose();
            DisposeFileSystemWatcher();
            Logger.LogInfo(message);
            Manager.CompleteExit(exitCode);
        }

        /// <summary>
        /// Lets the next Awake have the session. An Awake that exits does this before anything
        /// else, see <see cref="AcquireInstanceMutex"/>.
        /// </summary>
        internal static void ReleaseInstanceMutex()
        {
            if (_instanceMutexOwned)
            {
                _instanceMutexOwned = false;
                _ = Bridge.ReleaseMutex(_instanceMutex);
            }
        }

        /// <summary>
        /// Handles the messages Awake posts to its own window.
        /// </summary>
        internal static void OnApplicationMessage(uint message, nuint wParam)
        {
            switch (message)
            {
                case TrayHelper.ExitSignalMessage:
                    Exit(Resources.AWAKE_EXIT_SIGNAL_MESSAGE, 0);
                    break;

                case TrayHelper.BoundProcessExitedMessage:
                    if (_boundProcess != 0 && Bridge.WaitForSingleObject(_boundProcess, 0) == Core.Native.Constants.WAIT_OBJECT_0)
                    {
                        LogProcessBindingTelemetry("Event Notified");

                        Logger.LogInfo($"Triggered PID-based exit handler for PID {_boundProcessId}.");
                        Exit(Resources.AWAKE_EXIT_BINDING_HOOK_MESSAGE, 0);
                    }

                    break;

                case TrayHelper.SettingsChangedMessage:
                    // Setting the timer again starts it anew.
                    TrayHelper.SetTimer(TimerId.SettingsChange, SettingsChangeDelayMilliseconds, Core.Native.Constants.TIMERV_DEFAULT_COALESCING);
                    break;

                case TrayHelper.ConsoleControlMessage:
                    Logger.LogInfo($"Exited through handler with control type: {(ControlType)(int)wParam}");
                    Exit(Resources.AWAKE_EXIT_MESSAGE, Environment.ExitCode);
                    break;
            }
        }

        /// <summary>
        /// Reads the settings file after it has changed.
        /// </summary>
        internal static void OnSettingsChangeTimer()
        {
            TrayHelper.KillTimer(TimerId.SettingsChange);
            HandleAwakeConfigChange();
        }

        private static void DisposeFileSystemWatcher()
        {
            if (_watcher != null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
                _watcher = null;
            }
        }

        // Opens the process Awake is to exit with. A process that cannot be opened, or that has
        // ended already, cannot be bound to.
        private static bool TryOpenProcess(long processId)
        {
            if (processId <= 0 || processId > uint.MaxValue)
            {
                return false;
            }

            nint handle = Bridge.OpenProcess(Core.Native.Constants.SYNCHRONIZE, 0, (uint)processId);
            if (handle == 0)
            {
                return false;
            }

            if (Bridge.WaitForSingleObject(handle, 0) == Core.Native.Constants.WAIT_OBJECT_0)
            {
                _ = Bridge.CloseHandle(handle);
                return false;
            }

            _boundProcess = handle;
            _boundProcessId = (uint)processId;
            return true;
        }

        private static long GetParentProcessId()
        {
            ProcessBasicInformation information = default;
            uint returnLength;

            int status = Bridge.NtQueryInformationProcess(Bridge.GetCurrentProcess(), 0, &information, (uint)sizeof(ProcessBasicInformation), &returnLength);

            return status != 0 ? 0 : information.InheritedFromUniqueProcessId;
        }

        // From here on Awake hears from the process it is bound to, and exits when it does.
        private static void WaitForBoundProcess([CallerMemberName] string memberName = "")
        {
            _boundBy = memberName;
            LogProcessBindingTelemetry("waiting for Event");

            if (NativeWait.Register(_boundProcess, TrayHelper.BoundProcessExitedMessage) == 0)
            {
                Logger.LogError($"Could not open process {_boundProcessId} for an exit notification.");
            }
        }

        // The events that the shared RunnerHelper.WaitForPowerToysRunner writes for other modules.
        private static void LogProcessBindingTelemetry(string what)
        {
            PowerToysTelemetry.Log.WriteEvent(new DebugEvent
            {
                Message = $"[{typeof(Program).Assembly.GetName()}][{_boundBy}]WaitForPowerToysRunner {what} powerToysPID={_boundProcessId}",
            });
        }

        // Only one Awake runs in a session: the one that owns the mutex, from here until it
        // starts to exit.
        private static bool AcquireInstanceMutex()
        {
            fixed (char* name = Core.Constants.AppName)
            {
                Marshal.SetLastSystemError(0);
                _instanceMutex = Bridge.CreateMutexW(null, 1, name);
                int error = Marshal.GetLastSystemError();

                if (_instanceMutex == 0)
                {
                    return false;
                }

                if (error != Core.Native.Constants.ERROR_ALREADY_EXISTS)
                {
                    _instanceMutexOwned = true;
                    return true;
                }

                // There is an Awake already. It may be on its way out: PowerToys turns Awake off
                // and on again in one go, and the Awake it starts gets here in the time the one
                // it told to leave needs to be gone. An Awake that leaves lets go of the mutex
                // before it does anything else, so this wait is then over at once. An Awake that
                // stays keeps the mutex, and this one gives up after a moment.
                uint result = Bridge.WaitForSingleObject(_instanceMutex, InstanceHandoverMilliseconds);

                _instanceMutexOwned = result is Core.Native.Constants.WAIT_OBJECT_0 or Core.Native.Constants.WAIT_ABANDONED;
                return _instanceMutexOwned;
            }
        }

        // From here on Awake hears the PowerToys runner ask it to exit. The request is acted on
        // from the message loop, once Awake is up.
        private static void ListenForExitRequest()
        {
            // The runner sets the event and resets it right away, and a signal that nobody
            // waits for is lost. So the wait is made ready first, and takes the event the
            // moment the event exists and others can find it by its name. Nothing is done
            // between the two calls: what lies between them, about a microsecond, is all the
            // time in which a request can still go unheard.
            nint wait = NativeWait.Create(TrayHelper.ExitSignalMessage);

            int error = 0;
            fixed (char* name = PowerToys.Interop.Constants.AwakeExitEvent())
            {
                _exitEvent = Bridge.CreateEventW(null, 1, 0, name);
                if (_exitEvent == 0)
                {
                    error = Marshal.GetLastSystemError();
                }
                else if (wait != 0)
                {
                    NativeWait.Rearm(wait, _exitEvent);
                }
            }

            if (_exitEvent == 0)
            {
                Logger.LogError("Could not create the exit event. Error code: " + error);
            }
            else if (wait == 0)
            {
                Logger.LogError("Could not wait for the exit event.");
            }
        }

        private static void HandleCommandLineArguments(bool usePtConfig, bool displayOn, uint timeLimit, int pid, string expireAt, bool useParentPid)
        {
            if (pid == 0 && !useParentPid)
            {
                Logger.LogInfo("No PID specified. Allocating console...");
                Bridge.FreeConsole();
                AllocateLocalConsole();
            }
            else
            {
                Logger.LogInfo("Starting with PID binding.");
                _startedFromPowerToys = true;
            }

            Logger.LogInfo($"The value for --use-pt-config is: {usePtConfig}");
            Logger.LogInfo($"The value for --display-on is: {displayOn}");
            Logger.LogInfo($"The value for --time-limit is: {timeLimit}");
            Logger.LogInfo($"The value for --pid is: {pid}");
            Logger.LogInfo($"The value for --expire-at is: {expireAt}");
            Logger.LogInfo($"The value for --use-parent-pid is: {useParentPid}");

            if (usePtConfig)
            {
                // Configuration file is used, therefore we disregard any other command-line parameter
                // and instead watch for changes in the file. This is used as a priority against all other arguments,
                // so if --use-pt-config is applied the rest of the arguments are irrelevant.
                Manager.IsUsingPowerToysConfig = true;

                try
                {
                    string? settingsPath = _settingsUtils!.GetSettingsFilePath(Core.Constants.AppName);

                    Logger.LogInfo($"Reading configuration file: {settingsPath}");

                    if (!File.Exists(settingsPath))
                    {
                        Logger.LogError("The settings file does not exist. Scaffolding default configuration...");

                        AwakeSettings scaffoldSettings = new();
                        _settingsUtils.SaveSettings(JsonSerializer.Serialize(scaffoldSettings), Core.Constants.AppName);
                    }

                    ScaffoldConfiguration(settingsPath);

                    if (pid != 0)
                    {
                        if (!TryOpenProcess(pid))
                        {
                            Logger.LogError($"PID {pid} does not exist or is not accessible. Exiting.");
                            Exit(Resources.AWAKE_EXIT_PROCESS_BINDING_FAILURE_MESSAGE, 1);
                        }

                        Logger.LogInfo($"Bound to target process while also using PowerToys settings: {pid}");
                        WaitForBoundProcess();
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError($"There was a problem with the configuration file. Make sure it exists. {ex.Message}");
                }
            }
            else if (pid != 0 || useParentPid)
            {
                HandleProcessScopedKeepAwake(pid, useParentPid, displayOn);
            }
            else
            {
                // Date-based binding takes precedence over timed configuration, so we want to
                // check for that first.
                if (!string.IsNullOrWhiteSpace(expireAt))
                {
                    try
                    {
                        DateTimeOffset expirationDateTime = DateTimeOffset.Parse(expireAt, CultureInfo.CurrentCulture);
                        Logger.LogInfo($"Operating in thread ID {Environment.CurrentManagedThreadId}.");
                        Manager.SetExpirableKeepAwake(expirationDateTime, displayOn);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError($"Could not parse date string {expireAt} into a DateTimeOffset object.");
                        Logger.LogError(ex.Message);
                    }
                }
                else
                {
                    AwakeMode mode = timeLimit <= 0 ? AwakeMode.INDEFINITE : AwakeMode.TIMED;

                    if (mode == AwakeMode.INDEFINITE)
                    {
                        Manager.SetIndefiniteKeepAwake(displayOn);
                    }
                    else
                    {
                        Manager.SetTimedKeepAwake(timeLimit, displayOn);
                    }
                }
            }
        }

        /// <summary>
        /// Start a process-scoped keep-awake session. The application will keep the system awake
        /// indefinitely until the target process terminates.
        /// </summary>
        /// <param name="pid">The explicit process ID to monitor.</param>
        /// <param name="useParentPid">A flag indicating whether the application should monitor its
        /// parent process.</param>
        /// <param name="displayOn">Whether to keep the display on during the session.</param>
        private static void HandleProcessScopedKeepAwake(int pid, bool useParentPid, bool displayOn)
        {
            // We prioritize a user-provided PID over the parent PID. If both are given on the
            // command line, the --pid value will be used.
            if (pid != 0)
            {
                if (pid == Environment.ProcessId)
                {
                    Logger.LogError("Awake cannot bind to itself, as this would lead to an indefinite keep-awake state.");
                    Exit(Resources.AWAKE_EXIT_BIND_TO_SELF_FAILURE_MESSAGE, 1);
                }

                if (!TryOpenProcess(pid))
                {
                    Logger.LogError($"PID {pid} does not exist or is not accessible. Exiting.");
                    Exit(Resources.AWAKE_EXIT_PROCESS_BINDING_FAILURE_MESSAGE, 1);
                }
            }
            else if (useParentPid && !TryOpenProcess(GetParentProcessId()))
            {
                // The parent process could not be identified.
                Logger.LogError("Failed to identify a parent process for binding.");
                Exit(Resources.AWAKE_EXIT_PARENT_BINDING_FAILURE_MESSAGE, 1);
            }

            // We have a valid non-zero PID to monitor.
            Logger.LogInfo($"Bound to target process: {_boundProcessId}");

            // Sets the keep-awake plan and updates the tray icon.
            Manager.SetIndefiniteKeepAwake(displayOn, _boundProcessId);

            // Synchronize with the target process, and trigger Exit() when it finishes.
            WaitForBoundProcess();
        }

        private static void AllocateLocalConsole()
        {
            Manager.AllocateConsole();

            _ = Bridge.SetConsoleCtrlHandler(&OnConsoleControl, 1);

            Trace.Listeners.Add(new ConsoleTraceListener());
        }

        // Runs on a thread of the console when its window is closed, Ctrl+C is pressed in it or
        // the session ends. Exiting is the business of the main thread; this thread tells it and
        // stays out of the way. Windows ends the process when this returns, so it does not
        // return while Awake is at it.
        [UnmanagedCallersOnly]
        private static int OnConsoleControl(uint controlType)
        {
            // Without its window Awake has not got that far yet, or is on its way out already:
            // there is nobody to tell, and Windows deals with the event.
            if (TrayHelper.PostToSelf(TrayHelper.ConsoleControlMessage, controlType))
            {
                Bridge.Sleep(ConsoleExitTimeoutMilliseconds);
            }

            return 0;
        }

        private static void ScaffoldConfiguration(string settingsPath)
        {
            try
            {
                SetupFileSystemWatcher(settingsPath);
                InitializeSettings();
                ProcessSettings();
            }
            catch (Exception ex)
            {
                Logger.LogError($"An error occurred scaffolding the configuration. Error details: {ex.Message}");
            }
        }

        private static void SetupFileSystemWatcher(string settingsPath)
        {
            string directory = Path.GetDirectoryName(settingsPath)!;
            string fileName = Path.GetFileName(settingsPath);

            _watcher = new FileSystemWatcher
            {
                Path = directory,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                Filter = fileName,
            };

            // These run on a thread of the thread pool, which only passes the news on.
            _watcher.Changed += (_, _) => TrayHelper.PostToSelf(TrayHelper.SettingsChangedMessage);
            _watcher.Created += (_, _) => TrayHelper.PostToSelf(TrayHelper.SettingsChangedMessage);
            _watcher.EnableRaisingEvents = true;
        }

        private static void InitializeSettings()
        {
            AwakeSettings settings = Manager.ModuleSettings?.GetSettings<AwakeSettings>(Core.Constants.AppName) ?? new AwakeSettings();
            TrayHelper.SetTray(settings, _startedFromPowerToys);
        }

        private static void HandleAwakeConfigChange()
        {
            try
            {
                Logger.LogInfo("Detected a settings file change. Updating configuration...");
                ProcessSettings();
            }
            catch (Exception e)
            {
                Logger.LogError($"Could not handle Awake configuration change. Error: {e.Message}");
            }
        }

        private static void ProcessSettings()
        {
            try
            {
                AwakeSettings settings = _settingsUtils!.GetSettings<AwakeSettings>(Core.Constants.AppName)
                    ?? throw new InvalidOperationException("Settings are null.");

                Logger.LogInfo($"Identified custom time shortcuts for the tray: {settings.Properties.CustomTrayTimes.Count}");

                Manager.SetAllowDisplayOffWhileLocked(settings.Properties.AllowDisplayOffWhileLocked);

                switch (settings.Properties.Mode)
                {
                    case AwakeMode.PASSIVE:
                        Manager.SetPassiveKeepAwake();
                        break;

                    case AwakeMode.INDEFINITE:
                        Manager.SetIndefiniteKeepAwake(settings.Properties.KeepDisplayOn);
                        break;

                    case AwakeMode.TIMED:
                        uint computedTime = (settings.Properties.IntervalHours * 3600) + (settings.Properties.IntervalMinutes * 60);
                        Manager.SetTimedKeepAwake(computedTime, settings.Properties.KeepDisplayOn);
                        break;

                    case AwakeMode.EXPIRABLE:
                        // When we are loading from the settings file, let's make sure that we never
                        // get users in a state where the expirable keep-awake is in the past.
                        if (settings.Properties.ExpirationDateTime <= DateTimeOffset.Now)
                        {
                            settings.Properties.ExpirationDateTime = DateTimeOffset.Now.AddMinutes(5);
                            _settingsUtils.SaveSettings(JsonSerializer.Serialize(settings), Core.Constants.AppName);

                            // Return here - the FileSystemWatcher will re-trigger ProcessSettings
                            // with the corrected expiration time, which will then call SetExpirableKeepAwake.
                            // This matches the pattern used by mode setters (e.g., SetExpirableKeepAwake line 292).
                            return;
                        }

                        Manager.SetExpirableKeepAwake(settings.Properties.ExpirationDateTime, settings.Properties.KeepDisplayOn);
                        break;

                    default:
                        Logger.LogError("Unknown mode of operation. Check config file.");
                        break;
                }

                TrayHelper.SetTray(settings, _startedFromPowerToys);
            }
            catch (Exception ex)
            {
                Logger.LogError($"There was a problem reading the configuration file. Error: {ex.GetType()} {ex.Message}");
            }
        }
    }
}
