@echo off
setlocal
cd /d "%~dp0"
set "WP_COMPILER=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%WP_COMPILER%" (
  echo .NET Framework 4.x compiler was not found.
  exit /b 1
)
set "WP_TARGET=..\WindowsPerformance.exe"
if not "%~1"=="" set "WP_TARGET=%~f1"
"%WP_COMPILER%" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /warnaserror+ /codepage:65001 /utf8output /out:"%WP_TARGET%" /win32manifest:app.manifest /win32icon:"..\favicon.ico" /resource:"..\favicon.ico",WindowsPerformance.ico /resource:catalog.json,catalog.json /resource:Roomy-LICENSE.txt,Roomy-LICENSE.txt /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Management.dll /reference:System.ServiceProcess.dll /reference:System.Web.Extensions.dll /reference:Microsoft.CSharp.dll WindowsPerformance.cs Program.cs WorkerChannel.cs SettingsBackupStore.cs Interface.cs ComputerInfo.cs SystemCapabilities.cs GraphicsCapabilities.cs NvidiaProfile.cs CompatibilityTests.cs DesktopStyle.cs OptimizationLevels.cs UiTables.cs SettingsUiTests.cs Maintenance.cs RegistryRules.cs RegistryDiagnostics.cs StartupEntries.cs StartupTasks.cs StartupPanel.cs CacheCatalog.cs SteamStorage.cs DiskReview.cs DiskOverview.cs DiskReminders.cs ReminderDialog.cs AppDataReview.cs MaintenanceWindow.cs MaintenanceReview.cs MaintenanceOverview.cs ExplorerSelection.cs SpaceUsage.cs Tests.cs WorkerChannelTests.cs SettingsSecurityTests.cs HistoryTests.cs DiskAnalysisTests.cs StartupRegistryTests.cs
exit /b %errorlevel%
