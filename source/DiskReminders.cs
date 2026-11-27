using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WindowsPerformance {
enum DesktopLaunch { Foreground, Tray, Exit }
sealed class ReminderOptions {
    public bool Tray,LowSpace,Weekly;
    public int ThresholdGiB=10, IntervalMinutes=30;
    public long QuietUntilUtc,NextWeeklyUtc;
    internal string LoadWarning;
    internal DesktopLaunch LaunchMode(bool background) {
        if(!background || LoadWarning!=null) return DesktopLaunch.Foreground;
        return Tray ? DesktopLaunch.Tray : DesktopLaunch.Exit;
    }

    internal void Validate() {
        if(ThresholdGiB<1 || ThresholdGiB>500) ThresholdGiB=10;
        if(IntervalMinutes!=30 && IntervalMinutes!=60) IntervalMinutes=30;
    }
    internal bool Low(long free) { return LowSpace && free>=0 && free<(long)ThresholdGiB*1073741824; }
    internal bool CanRemind(DateTime utc) { return utc.Ticks>=QuietUntilUtc; }
    internal void Pause(DateTime utc) { QuietUntilUtc=utc.AddDays(1).Ticks; }
    internal bool WeeklyDue(DateTime utc) { return Weekly && NextWeeklyUtc>0 && utc.Ticks>=NextWeeklyUtc; }
    internal void SetWeekly(bool value,DateTime utc) {
        if(!value) NextWeeklyUtc=0;
        else if(!Weekly || NextWeeklyUtc<=0) NextWeeklyUtc=utc.AddDays(7).Ticks;
        Weekly=value;
    }
}

sealed class DiskReminders : IDisposable {
    const string RunKey=@"Software\Microsoft\Windows\CurrentVersion\Run", Entry="WindowsPerformanceDiskReminders";
    internal static string PreferencesPath {get {return Path.Combine(Util.Store,"disk-reminders.json");}}
    readonly string path=PreferencesPath;
    readonly MainWindow owner;
    readonly Func<bool> busy;
    readonly Action openOverview;
    readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer();
    readonly NotifyIcon icon=new NotifyIcon();
    readonly ContextMenuStrip menu=new ContextMenuStrip();
    ReminderOptions options;
    DateTime nextFree,nextAttempt;
    int weeklyStart;
    CancellationTokenSource weeklyScan;
    bool disposed,configuring;
    internal bool Exiting { get; private set; }
    internal bool KeepInTray { get { return options.Tray && !Exiting; } }

    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { internal uint Size,Tick; }
    [DllImport("user32.dll")]
    static extern bool GetLastInputInfo(ref LastInput input);

    internal static bool IdleOnAC() {
        var data=new LastInput { Size=(uint)Marshal.SizeOf(typeof(LastInput)) };
        return SystemInformation.PowerStatus.PowerLineStatus==PowerLineStatus.Online &&
            GetLastInputInfo(ref data) && unchecked((uint)Environment.TickCount-data.Tick)>=300000;
    }
    internal static ReminderOptions Read(string filename) {
        try {
            var saved=Util.Load<ReminderOptions>(filename);
            if(saved==null) throw new InvalidDataException("В файле нет параметров.");
            saved.Validate();
            saved.SetWeekly(saved.Weekly,DateTime.UtcNow);
            return saved;
        } catch(FileNotFoundException) { }
          catch(DirectoryNotFoundException) { }
          catch(Exception ex) {
            if(!CleanupFiles.ItemError(ex) && !(ex is InvalidDataException) && !(ex is InvalidOperationException) &&
               !(ex is FormatException) && !(ex is OverflowException)) throw;
            return new ReminderOptions {LoadWarning="Напоминания отключены. Не удалось прочитать "+filename+". "+ex.Message};
        }
        return new ReminderOptions();
    }

    internal DiskReminders(MainWindow owner,Func<bool> busy,Action openOverview,ReminderOptions preferences) {
        this.owner=owner; this.busy=busy; this.openOverview=openOverview;
        options=preferences;
        menu.Items.Add("Открыть Windows Performance",null,delegate { owner.RestoreWindow(); });
        menu.Items.Add("Проверить системный том",null,delegate { Review(); });
        menu.Items.Add("Отложить напоминания на сутки",null,delegate {
            try { QuietForDay(DateTime.UtcNow); } catch(Exception ex) {ShowError(ex);}
        });
        menu.Items.Add("Параметры напоминаний…",null,delegate {owner.RestoreMaintenance(); Configure();});
        menu.Items.Add("Выход",null,delegate {Exiting=true; owner.Close(); if(!owner.IsDisposed) Exiting=false;});
        icon.ContextMenuStrip=menu;
        icon.Icon=owner.Icon;
        icon.Text="Windows Performance · анализ диска";
        icon.DoubleClick+=delegate {owner.RestoreWindow();};
        icon.BalloonTipClicked+=delegate { Review(); };
        timer.Tick+=delegate { Tick(); };
        UpdateTimer();
    }

    void Review() {
        if(busy()) owner.RestoreWindow();
        else openOverview();
    }

    void UpdateTimer() {
        icon.Visible=options.Tray || options.LowSpace || options.Weekly;
        timer.Interval=weeklyScan==null ? 60000 : 3000;
        timer.Enabled=!configuring && (options.LowSpace || options.Weekly);
    }
    void QuietForDay(DateTime now) {
        options.Pause(now);
        Util.Save(path,options);
    }
    void Notify(string message,DateTime now) {
        QuietForDay(now);
        icon.ShowBalloonTip(10000,"Windows Performance",message+" Нажмите для нового анализа.",ToolTipIcon.Info);
    }

    async void Tick() {
        if(disposed) return;
        if(weeklyScan!=null) {
            if(busy() || !IdleOnAC() || !options.CanRemind(DateTime.UtcNow)) weeklyScan.Cancel();
            return;
        }
        var now=DateTime.UtcNow;
        if(busy() || !options.CanRemind(now)) return;
        string root=Path.GetPathRoot(Environment.SystemDirectory);
        try {
            if(options.LowSpace && now>=nextFree) {
                nextFree=now.AddMinutes(options.IntervalMinutes);
                long free=new DriveInfo(root).AvailableFreeSpace;
                if(options.Low(free)) { Notify("На томе "+root+" свободно "+SpaceUsage.SizeText(free)+".",now); return; }
            }
            if(!options.WeeklyDue(now) || now<nextAttempt || !IdleOnAC()) return;
            nextAttempt=now.AddMinutes(30);
            using(var source=new CancellationTokenSource(TimeSpan.FromMinutes(5))) {
                weeklyScan=source;
                UpdateTimer();
                try {
                    var folders=CacheCatalog.WeeklyFolders(root);
                    int first=weeklyStart;
                    if(folders.Length>0) weeklyStart=(first+1)%folders.Length;
                    long bytes=await Task.Run(()=>WeeklyCacheBytes(folders,now.AddDays(-7),source.Token,first));
                    if(disposed || source.IsCancellationRequested || busy() || !IdleOnAC() || !options.Weekly) return;
                    var completed=DateTime.UtcNow;
                    options.NextWeeklyUtc=completed.AddDays(7).Ticks;
                    if(bytes>=1073741824 && options.CanRemind(completed))
                        Notify("В кэшах и временных файлах найдено как минимум "+SpaceUsage.SizeText(bytes)+".",completed);
                    else Util.Save(path,options);
                } finally { weeklyScan=null; if(!disposed) UpdateTimer(); }
            }
        } catch(OperationCanceledException) { }
          catch(Exception ex) { if(!CleanupFiles.ItemError(ex)) throw; }
    }

    // Give every source a share of both budgets. Later sources inherit unused slots.
    internal static long WeeklyCacheBytes(CleanupFolder[] folders,DateTime cutoff,CancellationToken token,int first,
        int filesLeft=CleanupFiles.MaxFiles,int visitsLeft=CleanupFiles.MaxEntries) {
        var seen=new HashSet<string>(StringComparer.Ordinal);
        long bytes=0;
        for(int i=0;i<folders.Length;i++) {
            token.ThrowIfCancellationRequested();
            int remaining=folders.Length-i;
            int fileLimit=filesLeft/remaining, visitLimit=visitsLeft/remaining;
            if(fileLimit==0 || visitLimit==0) continue;
            var folder=folders[(first+i)%folders.Length];
            var scan=CleanupFiles.ScanBounded(new[]{folder},cutoff,token,fileLimit,shareDirectoryWrites:true,visitLimit:visitLimit);
            filesLeft-=scan.Files.Count;
            visitsLeft-=checked((int)scan.Visited);
            foreach(var file in scan.Files) {
                if(seen.Add(file.Path)) bytes+=file.Info.Bytes;
                if(bytes>=1073741824) return bytes;
            }
        }
        return bytes;
    }

    static string StartupCommand { get { return "\""+Application.ExecutablePath+"\" --background"; } }
    static bool Registered() {
        using(var key=Registry.CurrentUser.OpenSubKey(RunKey))
            return key!=null && String.Equals(key.GetValue(Entry) as string,StartupCommand,StringComparison.OrdinalIgnoreCase);
    }
    static void SetStartup(bool enabled) {
        using(var key=Registry.CurrentUser.CreateSubKey(RunKey)) WriteStartup(key,enabled);
    }
    internal static void WriteStartup(RegistryKey key,bool enabled) {
        var previous=key.GetValue(Entry);
        if(previous!=null && !String.Equals(previous as string,StartupCommand,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Имя автозапуска уже занято другой командой.");
        if(enabled) key.SetValue(Entry,StartupCommand,RegistryValueKind.String);
        else key.DeleteValue(Entry,false);
    }
    void ShowError(Exception ex) {
        MessageBox.Show(owner,ex.Message,"Напоминания о диске",MessageBoxButtons.OK,MessageBoxIcon.Warning);
    }
    internal void Configure() {
        if(disposed || busy()) return;
        if(weeklyScan!=null) weeklyScan.Cancel();
        configuring=true;
        timer.Stop();
        try {
            bool wasRegistered=Registered();
            using(var dialog=new ReminderDialog(options,wasRegistered)) {
                if(dialog.ShowDialog(owner)!=DialogResult.OK) return;
                var updated=dialog.Options;
                updated.QuietUntilUtc=options.QuietUntilUtc;
                updated.NextWeeklyUtc=options.NextWeeklyUtc;
                bool weekly=updated.Weekly;
                updated.Weekly=options.Weekly;
                updated.SetWeekly(weekly,DateTime.UtcNow);
                Util.Save(path,updated);
                if(wasRegistered!=dialog.Startup) {
                    try { SetStartup(dialog.Startup); } catch { Util.Save(path,options); throw; }
                }
                options=updated;
                nextFree=DateTime.MinValue;
            }
        } catch(Exception ex) { ShowError(ex); }
        finally { configuring=false; if(!disposed) UpdateTimer(); }
    }
    public void Dispose() {
        disposed=true;
        if(weeklyScan!=null) weeklyScan.Cancel();
        timer.Dispose();
        icon.Visible=false;
        icon.Dispose();
        menu.Dispose();
    }
}
}
