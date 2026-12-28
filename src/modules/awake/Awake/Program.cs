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
using System.Text;
using System.Threading;
using Awake.Core;
using Awake.Core.Models;
using Awake.Core.Native;
using Awake.Core.Native.Kernel32;
using Awake.Core.Native.Ntdll;
using Awake.Core.Native.Powrprof;
using Awake.Core.Settings;
using Awake.Properties;
using Awake.Telemetry;
using Microsoft.PowerToys.Telemetry;
using Microsoft.PowerToys.Telemetry.Events;

namespace Awake
{
    internal static unsafe class Program
    {
        // How long the handler of a console event gives Awake to exit before it lets Windows
        // deal with the event.
        private const uint ConsoleExitTimeoutMilliseconds = 10_000;

        // As the shared PowerToys logger does it: the folders of at most this many old versions
        // are removed each time Awake starts, with a pause after each.
        private const int MaximumOldLogDirectories = 3;
        private const uint LogCleanupPauseMilliseconds = 500;

        // How long an Awake that starts waits for one that is there already to leave.
        private const uint InstanceHandoverMilliseconds = 250;

        private static readonly ETWTrace _etwTrace = new();

        private static nint _instanceMutex;
        private static bool _instanceMutexOwned;
        private static nint _exitEvent;

        // The process Awake exits with, when it is bound to one.
        private static nint _boundProcess;
        private static uint _boundProcessId;
        private static string? _boundBy;

        private static string[]? _oldLogDirectories;
        private static int _oldLogDirectoryIndex;

        /// <summary>
        /// Gets a value indicating whether Awake is bound to another process, as it is when
        /// PowerToys starts it. The tray menu then has no entry to exit Awake.
        /// </summary>
        internal static bool StartedFromPowerToys { get; private set; }

        private static int Main(string[] args)
        {
            var rootCommand = BuildRootCommand();

            _ = Bridge.AttachConsole(Core.Native.Constants.ATTACH_PARENT_PROCESS);

            var parseResult = rootCommand.Parse(args);

            if (parseResult.Tokens.Any(t => t.Value.ToLowerInvariant() is "--help" or "-h" or "-?"))
            {
                // Print help and exit.
                return Invoke(parseResult);
            }

            if (parseResult.Errors.Count > 0)
            {
                // Shows errors and returns non-zero.
                LogCLITelemetry(successful: false);
                return Invoke(parseResult);
            }

            if (parseResult.Action != rootCommand.Action)
            {
                return Invoke(parseResult);
            }

            bool instantiated = AcquireInstanceMutex();
            if (instantiated)
            {
                // This is the Awake that runs. It listens for the request to exit before it does
                // anything else, so that the time in which a request goes unheard is as short as
                // starting a process allows.
                ListenForExitRequest();
            }

            LoadLanguage();

            AppDomain.CurrentDomain.UnhandledException += AwakeUnhandledExceptionCatcher;

            if (!TrayHelper.CreateWindow())
            {
                Exit(Resources.AWAKE_EXIT_MESSAGE, 1);
                return 1;
            }

            TrayHelper.SetShellIcon(Core.Constants.FullAppName, TrayIcon.Default);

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
                    Logger.LogInfo(DescribePowerCapabilities());

                    var result = parseResult.Invoke();
                    LogCLITelemetry(successful: result == 0);

                    // What Awake noted while it started is written now. From here on the log file
                    // keeps up with what Awake does.
                    Logger.Release();
                    StartLogCleanup();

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

        // Shows the help or the errors, after which Awake ends.
        private static int Invoke(ParseResult parseResult)
        {
            int exitCode = parseResult.Invoke();
            Logger.Flush();
            return exitCode;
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

        // The language chosen in the PowerToys settings, when one was chosen there. Otherwise
        // Awake speaks the display language of Windows.
        private static void LoadLanguage()
        {
            string path = Path.Combine(Core.Constants.GetAppDataDirectory(), Core.Constants.LanguageFileName);

            byte[]? content = NativeFile.ReadAllBytes(path, out _);
            if (content == null)
            {
                return;
            }

            // A language file that cannot be understood is as good as none.
            if (!SettingsSerializer.TryReadLanguageTag(content, out string appLanguage) || appLanguage.Length == 0)
            {
                return;
            }

            try
            {
                Thread.CurrentThread.CurrentUICulture = new CultureInfo(appLanguage);
            }
            catch (CultureNotFoundException ex)
            {
                Logger.LogError("CultureNotFoundException: " + ex.Message);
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
                    SettingsController.OnDirectoryChanged();
                    break;

                case TrayHelper.ConsoleControlMessage:
                    Logger.LogInfo($"Exited through handler with control type: {(ControlType)(int)wParam}");
                    Exit(Resources.AWAKE_EXIT_MESSAGE, Environment.ExitCode);
                    break;
            }
        }

        /// <summary>
        /// Removes the next log folder of an old version.
        /// </summary>
        internal static void OnLogCleanupTimer()
        {
            TrayHelper.KillTimer(TimerId.LogCleanup);
            DeleteNextOldLogDirectory();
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
            fixed (char* name = Core.Constants.ExitEventName)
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
                Logger.BeginConsoleOutput();
                AllocateLocalConsole();
            }
            else
            {
                Logger.LogInfo("Starting with PID binding.");
                StartedFromPowerToys = true;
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

                SettingsController.Initialize();
                SettingsController.ApplyInitialSettings();
                SettingsController.StartWatching();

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

        // The power capabilities of the system, as JSON.
        private static string DescribePowerCapabilities()
        {
            SystemPowerCapabilities capabilities = default;
            Bridge.GetPwrCapabilities(&capabilities);

            StringBuilder json = new(1024);

            AppendFlag(json, "PowerButtonPresent", capabilities.PowerButtonPresent);
            AppendFlag(json, "SleepButtonPresent", capabilities.SleepButtonPresent);
            AppendFlag(json, "LidPresent", capabilities.LidPresent);
            AppendFlag(json, "SystemS1", capabilities.SystemS1);
            AppendFlag(json, "SystemS2", capabilities.SystemS2);
            AppendFlag(json, "SystemS3", capabilities.SystemS3);
            AppendFlag(json, "SystemS4", capabilities.SystemS4);
            AppendFlag(json, "SystemS5", capabilities.SystemS5);
            AppendFlag(json, "HiberFilePresent", capabilities.HiberFilePresent);
            AppendFlag(json, "FullWake", capabilities.FullWake);
            AppendFlag(json, "VideoDimPresent", capabilities.VideoDimPresent);
            AppendFlag(json, "ApmPresent", capabilities.ApmPresent);
            AppendFlag(json, "UpsPresent", capabilities.UpsPresent);
            AppendFlag(json, "ThermalControl", capabilities.ThermalControl);
            AppendFlag(json, "ProcessorThrottle", capabilities.ProcessorThrottle);
            AppendNumber(json, "ProcessorMinThrottle", capabilities.ProcessorMinThrottle);
            AppendNumber(json, "ProcessorMaxThrottle", capabilities.ProcessorMaxThrottle);
            AppendFlag(json, "FastSystemS4", capabilities.FastSystemS4);
            AppendFlag(json, "Hiberboot", capabilities.Hiberboot);
            AppendFlag(json, "WakeAlarmPresent", capabilities.WakeAlarmPresent);
            AppendFlag(json, "AoAc", capabilities.AoAc);
            AppendFlag(json, "DiskSpinDown", capabilities.DiskSpinDown);
            AppendNumber(json, "HiberFileType", capabilities.HiberFileType);
            AppendFlag(json, "AoAcConnectivitySupported", capabilities.AoAcConnectivitySupported);
            AppendFlag(json, "SystemBatteriesPresent", capabilities.SystemBatteriesPresent);
            AppendFlag(json, "BatteriesAreShortTerm", capabilities.BatteriesAreShortTerm);

            AppendName(json, "BatteryScale").Append('[');
            AppendBatteryScale(json, capabilities.BatteryScale0).Append(',');
            AppendBatteryScale(json, capabilities.BatteryScale1).Append(',');
            AppendBatteryScale(json, capabilities.BatteryScale2).Append(']');

            AppendState(json, "AcOnLineWake", capabilities.AcOnLineWake);
            AppendState(json, "SoftLidWake", capabilities.SoftLidWake);
            AppendState(json, "RtcWake", capabilities.RtcWake);
            AppendState(json, "MinDeviceWakeState", capabilities.MinDeviceWakeState);
            AppendState(json, "DefaultLowLatencyWake", capabilities.DefaultLowLatencyWake);

            return json.Append('}').ToString();
        }

        private static StringBuilder AppendName(StringBuilder json, string name)
        {
            return json.Append(json.Length == 0 ? '{' : ',').Append('"').Append(name).Append("\":");
        }

        private static void AppendFlag(StringBuilder json, string name, byte value)
        {
            AppendName(json, name).Append(value != 0 ? "true" : "false");
        }

        private static void AppendNumber(StringBuilder json, string name, uint value)
        {
            AppendName(json, name).Append(value);
        }

        private static void AppendState(StringBuilder json, string name, SystemPowerState value)
        {
            AppendName(json, name).Append('"').Append(value.ToString()).Append('"');
        }

        private static StringBuilder AppendBatteryScale(StringBuilder json, BatteryReportingScale scale)
        {
            return json.Append("{\"Granularity\":").Append(scale.Granularity).Append(",\"Capacity\":").Append(scale.Capacity).Append('}');
        }

        // Opens the console window that Awake shows the log in when it is started on its own.
        private static void AllocateLocalConsole()
        {
            _ = Bridge.FreeConsole();
            _ = Bridge.AllocConsole();

            nint output;
            fixed (char* name = "CONOUT$")
            {
                output = Bridge.CreateFileW(
                    name,
                    Core.Native.Constants.GENERIC_READ | Core.Native.Constants.GENERIC_WRITE,
                    Core.Native.Constants.FILE_SHARE_WRITE,
                    null,
                    Core.Native.Constants.OPEN_ALWAYS,
                    0,
                    0);
            }

            _ = Bridge.SetConsoleCtrlHandler(&OnConsoleControl, 1);

            if (output != Core.Native.Constants.INVALID_HANDLE_VALUE)
            {
                _ = Bridge.SetStdHandle(Core.Native.Constants.STD_OUTPUT_HANDLE, output);
                Logger.AttachConsole(output);
            }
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

        // Finds the log folders of older versions, oldest first.
        private static void StartLogCleanup()
        {
            try
            {
                string root = Logger.GetLogRootDirectory();
                if (!Directory.Exists(root))
                {
                    return;
                }

                string current = Logger.GetLogDirectory();
                string[] directories = Directory.GetDirectories(root);

                int count = 0;
                long[] created = new long[directories.Length];

                for (int i = 0; i < directories.Length; i++)
                {
                    string directory = directories[i];
                    if (string.Equals(directory, current, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Insert in order of creation.
                    long ticks = Directory.GetCreationTimeUtc(directory).Ticks;
                    int position = count++;
                    while (position > 0 && created[position - 1] > ticks)
                    {
                        created[position] = created[position - 1];
                        directories[position] = directories[position - 1];
                        position--;
                    }

                    created[position] = ticks;
                    directories[position] = directory;
                }

                if (count == 0)
                {
                    return;
                }

                Array.Resize(ref directories, Math.Min(count, MaximumOldLogDirectories));
                _oldLogDirectories = directories;
                _oldLogDirectoryIndex = 0;

                DeleteNextOldLogDirectory();
            }
            catch (Exception ex)
            {
                Logger.LogError("Error cleaning up old log folders" + Environment.NewLine + ex);
            }
        }

        private static void DeleteNextOldLogDirectory()
        {
            string[]? directories = _oldLogDirectories;
            if (directories == null || _oldLogDirectoryIndex >= directories.Length)
            {
                _oldLogDirectories = null;
                return;
            }

            string directory = directories[_oldLogDirectoryIndex++];

            try
            {
                Directory.Delete(directory, true);
                Logger.LogInfo("Deleted old log directory: " + directory);
            }
            catch (Exception ex)
            {
                Logger.LogError("Failed to delete old log directory: " + directory + Environment.NewLine + ex);
            }

            if (_oldLogDirectoryIndex < directories.Length)
            {
                TrayHelper.SetTimer(TimerId.LogCleanup, LogCleanupPauseMilliseconds, LogCleanupPauseMilliseconds);
            }
            else
            {
                _oldLogDirectories = null;
            }
        }
    }
}
