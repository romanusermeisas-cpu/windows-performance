using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace WindowsPerformance {
public static class Program {
    internal const string ProductVersion="2.7.2";
    public static Option[] Catalog() {
        using(Stream s=Assembly.GetExecutingAssembly().GetManifestResourceStream("catalog.json"))
        using(var r=new StreamReader(s,Encoding.UTF8))return Util.Json().Deserialize<Option[]>(r.ReadToEnd());
    }
    internal static int ReportFailure(string output,Exception original,TextWriter errors) {
        string message=original.ToString();
        try { File.WriteAllText(output+".error.txt",message,Encoding.UTF8); }
        catch(Exception ex) {
            if(!CleanupFiles.ItemError(ex)) throw;
            try { errors.WriteLine(message); }
            catch(IOException) { }
            catch(ObjectDisposedException) { }
        }
        return 1;
    }
    static void RunDesktop(Engine engine,string render,bool background) {
        if(render!=null || Util.Admin) {
            if(!background) using(var form=new MainWindow(engine,render)) Application.Run(form);
            return;
        }
        var preferences=DiskReminders.Read(DiskReminders.PreferencesPath);
        var launch=preferences.LaunchMode(background);
        if(launch==DesktopLaunch.Exit) return;
        string name=@"Local\WindowsPerformance-Desktop-"+Util.Sid;
        bool first;
        using(var wake=new EventWaitHandle(false,EventResetMode.AutoReset,name+"-open"))
        using(var instance=new Mutex(false,name,out first)) {
            if(!first) { if(launch==DesktopLaunch.Foreground) wake.Set(); return; }
            using(var form=new MainWindow(engine,null,background,preferences)) {
                RegisteredWaitHandle listener=null;
                form.Shown+=delegate {
                    listener=ThreadPool.RegisterWaitForSingleObject(wake,delegate {
                        try { form.BeginInvoke((Action)form.RestoreWindow); }
                        catch(InvalidOperationException) { }
                    },null,Timeout.Infinite,false);
                };
                try { Application.Run(form); }
                finally { if(listener!=null) listener.Unregister(null); }
            }
        }
    }
    const string Usage="WindowsPerformance.exe [--background | --inventory файл.json | --report файл.json/файл.txt | --scan-report [C:] файл.txt | --self-test файл.txt | --render файл.png]";

    internal static bool ValidArguments(string[] args,out string output) {
        output=null;
        if(args.Length==0) return true;
        switch(args[0]) {
            case "--help": case "--background": return args.Length==1;
            case "--worker": return args.Length==4;
            case "--inventory": case "--report": case "--self-test": case "--render":
                if(args.Length!=2) return false;
                break;
            case "--scan-report":
                if(args.Length!=2 && args.Length!=3) return false;
                break;
            default: return false;
        }
        if(String.IsNullOrWhiteSpace(args[args.Length-1])) return false;
        output=args[args.Length-1];
        return true;
    }

    [STAThread]public static int Main(string[] args) {
        string output;
        if(!ValidArguments(args,out output)) { Console.Error.WriteLine(Usage);return 2; }
        string command=args.FirstOrDefault();
        if(command=="--help") {Console.WriteLine(Usage);return 0;}
        try {
            if(command=="--scan-report") {
                string drive=args.Length==3 ? args[1] : Path.GetPathRoot(Environment.SystemDirectory).Substring(0,2);
                Util.SaveText(output,DiskOverview.Scan(drive,CancellationToken.None).TextReport());return 0;
            }
            Option[] options=Catalog();
            if(command=="--self-test") {Tests.Run(options,output);return 0;}
            var engine=new Engine(new RealSystem(),Util.Store,options);
            switch(command) {
                case "--worker": return WorkerChannel.ExecuteWorker(engine,args);
                case "--inventory":
                    var states=engine.ProbeAll(options.ToDictionary(o=>o.Id,o=>o.Default));
                    Util.Save(output,options.Where(o=>states[o.Id].Available).Select(o=>new{Id=o.Id,Title=o.Title,Target=o.Default,State=states[o.Id]}).ToArray());return 0;
                case "--report":
                    var report=engine.Inventory(options.ToDictionary(o=>o.Id,o=>o.Default),new HashSet<string>());
                    if(String.Equals(Path.GetExtension(output),".txt",StringComparison.OrdinalIgnoreCase)) Util.SaveText(output,Engine.InventoryText(report));
                    else Util.Save(output,report);
                    return 0;
            }
            string render=command=="--render"?Path.GetFullPath(output):null;
            Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException+=delegate(object sender,ThreadExceptionEventArgs error){
                if(render!=null){Environment.ExitCode=ReportFailure(render,error.Exception,Console.Error);Application.Exit();}
                else MessageBox.Show(error.Exception.Message,"Ошибка интерфейса — настройки не применяются автоматически",MessageBoxButtons.OK,MessageBoxIcon.Error);
            };
            RunDesktop(engine,render,command=="--background");
            return Environment.ExitCode;
        }catch(Exception ex){
            if(output!=null) return ReportFailure(output,ex,Console.Error);
            if(command==null) MessageBox.Show(ex.Message,"Windows Performance",MessageBoxButtons.OK,MessageBoxIcon.Error);
            else Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
}
