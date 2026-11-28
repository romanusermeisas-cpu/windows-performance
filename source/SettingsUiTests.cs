using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindowsPerformance {
public partial class MainWindow {
    void SelectTestOption(string id) {
        Option option=engine.Get(id);
        tabs.SelectedTab=tabs.TabPages.Cast<TabPage>().Single(page=>page.Text==option.Tab);
        var row=tables[option.Tab].Items[id];
        row.Selected=true;row.Focused=true;row.EnsureVisible();
        SyncDetail();
    }
    async Task ExerciseStartupUi(Action<bool,string> verify) {
        var fake=new FakeSystem(); fake.Reg[StartupEntries.UserRun+"|fixture"]=new RegData {Exists=true,Kind="String",Text="fixture.exe"};
        using(var host=new Form {Size=new Size(850,500),ShowInTaskbar=false}) {
            var panel=new StartupPanel(new StartupEntries(fake,"",""));host.Controls.Add(panel);host.Show(this);
            await panel.RefreshEntries();
            var table=panel.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<ResultTable>().Single();
            table.SortColumn(0);table.Items[0].Selected=true;
            bool reviewed=false;
            await panel.ChangeSelected(dialog=>{
                var data=((TableLayoutPanel)dialog.Controls[0]).Controls.OfType<ResultTable>().Single();
                reviewed=dialog.AcceptButton==dialog.CancelButton && data.Items[0].SubItems[1].Text=="fixture.exe" &&
                    data.Items[0].SubItems[2].Text==StartupEntries.UserRun;
                dialog.CancelButton.PerformClick();
            });
            verify(reviewed && fake.Writes==0,"Cancelling startup pause shows the exact command and source without making changes");
            await panel.ChangeSelected(dialog=>{
                var layout=(TableLayoutPanel)dialog.Controls[0];
                var buttons=(FlowLayoutPanel)layout.GetControlFromPosition(0,3);
                buttons.Controls.OfType<Button>().Single(b=>b.DialogResult==DialogResult.OK).PerformClick();
            });
            verify(table.Items.Count==1 && ((StartupEntry)table.Items[0].Tag).Paused && fake.Writes==2,
                "Confirmed pause refreshes the sorted inventory and makes the saved entry available for restoration");
            host.Close();
        }
    }
    async Task ExerciseUi(string report) {
        var checks=new List<string>();
        Action<bool,string> verify=(ok,name)=>{if(!ok)throw new InvalidOperationException("UI test failed: "+name);checks.Add("PASS: "+name);};
        verify(tabs.TabPages.Count==7,"Seven tabs rendered");
        verify(maintenance==null && startup==null,"Unopened cleanup and startup tabs do not construct their panels during startup");
        var readGate=new TaskCompletionSource<Dictionary<string,Status>>();
        var stateRefresh=RefreshStates(true,targets=>readGate.Task);
        try {
            verify(!stateRefresh.IsCompleted && readingSettings && CanCloseWindow(()=>false),
                "Closing during read-only startup checks does not require a worker decision");
        } finally { readGate.SetResult(new Dictionary<string,Status>(states)); }
        await stateRefresh;
        verify(new HashSet<string>(tables.Values.SelectMany(table=>table.Items.Cast<ListViewItem>().Select(row=>(string)row.Tag)))
            .SetEquals(states.Where(pair=>pair.Value.Available).Select(pair=>pair.Key)),"Startup lists exactly the settings supported on this machine");
        if(!Util.Admin) {
            var invalidPreferences=new ReminderOptions {LoadWarning="Не удалось прочитать настройки напоминаний."};
            using(var recoveryWindow=new MainWindow(engine,null,true,invalidPreferences))
                verify(recoveryWindow.Opacity==1,"A background launch with unreadable preferences creates a visible window");
        }
        var mast=Controls.OfType<TableLayoutPanel>().Single();
        var fileButton=actions.Controls.OfType<Button>().Single(b=>b.AccessibleRole==AccessibleRole.ButtonMenu);
        fileButton.PerformClick();
        verify(fileButton.ContextMenuStrip.Visible && fileButton.ContextMenuStrip.Items.OfType<ToolStripMenuItem>().Select(i=>i.Text)
            .SequenceEqual(new[]{"Сохранить конфиг","Загрузить конфиг","Экспорт отчёта","Журналы"}),
            "The files menu opens and retains profile, export and log commands");
        fileButton.ContextMenuStrip.Close();
        verify(toolbar.Controls.Cast<Control>().All(c=>c.Bottom<=toolbar.ClientSize.Height&&c.Right<=toolbar.ClientSize.Width),"Toolbar controls fit at default window size");
        Size priorSize=Size;Size=MinimumSize;PerformLayout();
        verify(hardwareDetails.Enabled && hardwareLines.All(label=>label.Visible && label.Text.Length>0 && label.Height>=label.Font.Height),
            "The hardware overview exposes OS, CPU, RAM and GPU at minimum window size");
        using(var inventory=ComputerDialog(computer)) {
            var table=(ResultTable)((TableLayoutPanel)inventory.Controls[0]).GetControlFromPosition(0,1);
            verify(table.Items.Count==computer.Details.Count && !table.CheckBoxes,"Computer details expose all reported properties in a read-only sortable table");
        }
        verify(mast.Controls.Cast<Control>().All(c=>mast.ClientRectangle.Contains(c.Bounds)) && mast.Bottom<=sections.Top,
            "Brand, privilege status and help fit in the masthead above the section tabs");
        verify(toolbar.Controls.Cast<Control>().All(c=>c.Bottom<=toolbar.ClientSize.Height&&c.Right<=toolbar.ClientSize.Width),"Toolbar controls fit at minimum window size");
        verify(actions.Controls.Cast<Control>().All(c=>c.Bottom<=actions.ClientSize.Height&&c.Right<=actions.ClientSize.Width),"Action buttons fit at minimum window size");
        verify(detail.ClientSize.Height>=detail.Font.Height*2,"The detail panel retains readable space at minimum window size");
        Size=priorSize;PerformLayout();
        verify(picked.SetEquals(states.Where(x=>x.Value.Done).Select(x=>x.Key)),"All and only detected matches initially checked");
        verify(Pending().Length==0 && !applyButton.Enabled,"Opening queues zero new changes and disables Apply");
        var initialMarks=new HashSet<string>(picked);
        levels.Level=5;
        var bundle=levels.Targets;
        var detected=bundle.ToDictionary(id=>id,id=>states[id]);
        levels.Level=0;
        foreach(string id in bundle) {states[id]=new Status {Available=true,Text="Тест"};picked.Remove(id);}
        picked.Add("taskbar");
        levels.Level=3;
        verify(levels.Targets.Length==7 && levels.Targets.All(id=>picked.Contains(id)) && bundle.All(id=>!engine.Get(id).Experimental),
            "The intensive level stages seven catalog targets without experiments or system writes");
        var levelGrid=(TableLayoutPanel)levels.Controls[0];
        var track=levelGrid.Controls.OfType<TrackBar>().Single();
        var maximum=levelGrid.Controls.OfType<Button>().Single(b=>b.Text=="Максимум");
        var normalIcon=maximum.Image;
        levels.Level=4;
        verify(track.Maximum-track.Minimum+1==6 && levels.Targets.Length==10 && levels.Targets.Contains("gamemode"),
            "The fifth position adds Game Mode and capture controls");
        maximum.PerformClick();
        verify(bundle.Length==13 && bundle.Distinct().Count()==13 && bundle.All(picked.Contains) && levels.Level==5 &&
            track.AccessibleDescription.Contains("Внимание!") && maximum.Image!=normalIcon,
            "Clicking the highest level stages the complete selection and exposes a distinct warning icon and text");
        var alert=levelGrid.Controls.OfType<Label>().Single(l=>l.Text.StartsWith("Внимание!"));
        if(!SystemInformation.HighContrast) {
            var pixel=((Bitmap)maximum.Image).GetPixel(6,12);
            verify(pixel.R>pixel.G*2 && alert.ForeColor.R>alert.ForeColor.G*2,"The maximum icon and visible warning use red");
        }
        Size=MinimumSize;Application.DoEvents();PerformLayout();
        verify(RectangleToScreen(ClientRectangle).Contains(alert.RectangleToScreen(alert.ClientRectangle)),
            "The maximum-level warning remains inside the visible main window");
        var clipped=levelGrid.Controls.OfType<Button>().Where(b=>b.PreferredSize.Width>b.Width).Select(b=>b.Text+" "+b.Width+"/"+b.PreferredSize.Width).ToArray();
        verify(clipped.Length==0,"All six level names fit their buttons at minimum width "+String.Join(", ",clipped));
        verify(TextRenderer.MeasureText(alert.Text,alert.Font,new Size(alert.ClientSize.Width,Int32.MaxValue),TextFormatFlags.WordBreak).Height<=alert.ClientSize.Height,
            "The entire maximum-level warning fits at the minimum window size");
        using(var image=new Bitmap(levels.Parent.Width,levels.Parent.Height)) {
            levels.Parent.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
            image.Save(Path.Combine(Path.GetDirectoryName(report),"hardware-and-levels.png"),System.Drawing.Imaging.ImageFormat.Png);
        }
        Size=priorSize;PerformLayout();
        levels.Level=3;
        verify(maximum.Image==normalIcon && !track.AccessibleDescription.Contains("Внимание!") && !picked.Contains("cpu_min"),
            "Leaving maximum restores the regular icon and removes only its automatic changes");
        MarkManual("edge_background");picked.Remove("edge_background");
        levels.Level=1;
        verify(picked.Contains("taskbar") && !picked.Contains("edge_start") && levels.Targets.Length==2,
            "Lowering the slider removes only its own pending marks and preserves earlier manual selections");
        levels.Level=3;
        verify(!picked.Contains("edge_background"),"Changing levels respects a manual override within the active slider session");
        levels.Level=0;
        verify(picked.Contains("taskbar") && !picked.Contains("animations"),"Manual level releases slider-owned selections");
        foreach(var pair in detected) states[pair.Key]=pair.Value;
        picked.Clear();foreach(string id in initialMarks) picked.Add(id); Rebuild();
        var previewPlan=engine.Prepare(new[]{new Selection{Id="transparency",Value=values["transparency"]}},false);
        using(var preview=SettingsDialog(previewPlan,true)) {
            var table=(ResultTable)((TableLayoutPanel)preview.Controls[0]).GetControlFromPosition(0,1);
            verify(preview.AcceptButton==preview.CancelButton && ((Button)preview.CancelButton).DialogResult==DialogResult.Cancel &&
                table.Items.Count==1 && !table.CheckBoxes && table.Items[0].SubItems[2].Text==previewPlan.Rows[0].Target,
                "Settings confirmation displays the actual preview snapshot in a read-only table and defaults to Cancel");
        }
        var selector=filter.OpenChoices();
        selector.SortColumn(0);
        var unmatched=selector.Items.Cast<ListViewItem>().Single(r=>Object.Equals(r.Tag,filter.Items[2]));
        unmatched.Selected=true;
        filter.AcceptChoice(selector);
        verify(filter.SelectedIndex==2 && !selector.Visible,"A sorted popup commits the original option and closes");
        filter.SelectedIndex=0;
        var mainTable=tables["Интерфейс"];
        SelectTestOption("transparency");
        mainTable.SortColumn(0);mainTable.SortColumn(0);
        Rebuild();
        verify(mainTable.SelectedItems.Count==1 && (string)mainTable.SelectedItems[0].Tag=="transparency" &&
            mainTable.Items.Cast<ListViewItem>().Select(r=>r.Text).SequenceEqual(mainTable.Items.Cast<ListViewItem>().Select(r=>r.Text)
                .OrderByDescending(t=>t,StringComparer.CurrentCultureIgnoreCase)),"Refreshing a sorted settings table preserves order, selected ID and detail");
        search.Text="nonexistent-windowsperformance-test-option";
        verify(currentId==null && !editor.Enabled && detailTitle.Text=="Подходящих настроек нет","Empty search clears stale details and disables the target editor");
        search.Text=engine.Get("priority").Title;
        verify(tabs.SelectedTab.Text==engine.Get("priority").Tab && currentId=="priority","Global search opens the tab and details containing the result");
        search.Clear();
        verify(profile.SelectedIndex==0&&!String.IsNullOrWhiteSpace(profile.Text),"Initial profile text available");
        SelectTestOption("transparency");verify(editor.SelectedIndex==0&&!String.IsNullOrWhiteSpace(editor.Text),"Value editor displays target");
        verify(detail.Text.Contains(engine.Get("transparency").Detail),"Full human-readable description displayed");
        SelectTestOption("priority");verify(!editor.Enabled&&!experiments.Checked,"Experimental editor initially locked");
        var locked=tables["Эксперименты"].Items["priority"];
        bool was=locked.Checked;
        if(!states["priority"].Done){locked.Checked=true;verify(locked.Checked==was,"Experimental checkbox cannot queue change while locked");}
        SelectTestOption("menus");
        editor.SelectedItem=editor.Items.Cast<Choice>().First(c=>c.Value=="@custom");
        custom.Value=1000;
        verify(values["menus"]=="1000"&&custom.Visible,"Custom numeric editor stays usable across preset values");
        values["menus"]=engine.Get("menus").Default;states["menus"]=engine.Probe(engine.Get("menus"),values["menus"]);
        search.Text="Прозрачность окон";
        verify(tables["Интерфейс"].Items.Count==1,"Search filters settings table rows");
        search.Text="";
        filter.SelectedIndex=3;
        verify(tables.Values.SelectMany(t=>t.Items.Cast<ListViewItem>()).All(n=>states[(string)n.Tag].Done),"Matching filter hides other statuses");
        filter.SelectedIndex=0;
        verify(tables.Values.SelectMany(t=>t.Items.Cast<ListViewItem>()).Count()==states.Count(x=>x.Value.Available),"The catalog shows only settings available on this PC");
        filter.SelectedIndex=4;
        verify(tables.Values.SelectMany(t=>t.Items.Cast<ListViewItem>()).All(n=>!engine.Get((string)n.Tag).Experimental),"Non-experimental filter excludes locked tweaks");
        filter.SelectedIndex=0;tabs.SelectedTab=tabs.TabPages.Cast<TabPage>().First(x=>x.Text=="Интерфейс");
        search.Text="Прозрачность окон";
        var hidden=picked.Where(id=>id!="transparency").OrderBy(id=>id).ToArray();
        MarkVisible(MarkMode.None);
        verify(!picked.Contains("transparency") && hidden.SequenceEqual(picked.OrderBy(id=>id)),"Clearing filtered settings preserves every hidden selection");
        MarkVisible(MarkMode.Invert);
        verify(!states["transparency"].Available || picked.Contains("transparency"),"Inverting filtered settings checks an eligible visible row");
        MarkVisible(MarkMode.All);
        verify(!states["transparency"].Available||picked.Contains("transparency"),"Visible selection queues available filtered options");
        search.Text="";
        var originalValues=new Dictionary<string,string>(values);
        ChangeValue("cpu_min","50");profile.SelectedIndex=2;
        verify(values["cpu_min"]==engine.Get("cpu_min").Default,"Preset replaces prior custom targets with its declared targets");
        profile.SelectedIndex=4;
        verify(values["cpu_min_dc"]=="5"&&values["cpu_max_dc"]=="99","Battery preset uses separate DC targets");
        verify(!Pending().Any(s=>engine.Get(s.Id).Experimental),"Presets do not queue locked experiments");
        foreach(var pair in originalValues){values[pair.Key]=pair.Value;states[pair.Key]=engine.Probe(engine.Get(pair.Key),pair.Value);}
        profile.SelectedIndex=0;filter.SelectedIndex=1;
        verify(tables.Values.SelectMany(t=>t.Items.Cast<ListViewItem>()).All(n=>picked.Contains((string)n.Tag)&&!states[(string)n.Tag].Done),"Pending filter shows only selected new values");
        filter.SelectedIndex=0;
        string[] ids={"transparency","menus"};
        foreach(string id in ids) {
            Option candidate=engine.Get(id);
            string target=candidate.Choices.Select(choice=>choice.Value).First(value=>!engine.Probe(candidate,value).Done);
            ChangeValue(id,target);
            picked.Add(id);
        }
        await Worker(new Request {Action="Apply"},request=>{
            verify(CanCloseWindow(()=>true) && !CanCloseWindow(()=>false),"A user can leave a pending worker or continue waiting");
            return Task.FromResult(new Result {Cancelled=true,Message="Отменено в тесте"});
        });
        verify(ids.All(id=>Pending().Any(s=>s.Id==id)),"UAC cancellation preserves all pending settings through the real UI refresh");
        foreach(string id in ids) ChangeValue(id,originalValues[id]);
        picked.Clear();foreach(var pair in states.Where(x=>x.Value.Done))picked.Add(pair.Key);
        Rebuild();SelectTestOption("transparency");
        verify(Pending().Length==0,"UI tests leave zero queued changes");
        sections.SelectedIndex=1;
        verify(maintenance.Visible && sections.SelectedTab.Text=="Анализ и очистка","Maintenance opens as a main-window tab");
        Size=MinimumSize;PerformLayout();
        await maintenance.Exercise(verify);
        Size=priorSize;PerformLayout();
        using(var bitmap=new Bitmap(Width,Height)) {
            DrawToBitmap(bitmap,new Rectangle(0,0,bitmap.Width,bitmap.Height));
            bitmap.Save(Path.Combine(Path.GetDirectoryName(report),"Maintenance-Preview.png"),System.Drawing.Imaging.ImageFormat.Png);
        }
        sections.SelectedIndex=2;
        while(startup.Busy) await Task.Delay(20);
        verify(startup.Loaded && startup.Visible,"Startup inventory opens as a main tab without applying actions");
        var originalMaintenance=maintenance;
        sections.SelectedIndex=1;
        verify(maintenance==originalMaintenance,"Reopening the cleanup tab retains its existing panel and results");
        await ExerciseStartupUi(verify);
        sections.SelectedIndex=0;
        checks.Add("COMPLETE: "+checks.Count+" UI checks passed; no settings applied.");
        File.WriteAllText(report,String.Join(Environment.NewLine,checks),Encoding.UTF8);
    }
}

sealed partial class MaintenancePanel {
    async Task ExerciseLargeCache(string fixture,Action<bool,string> verify) {
        const int count=5007;
        string dir=Directory.CreateDirectory(Path.Combine(fixture,"LargeCache")).FullName;
        string tail=Directory.CreateDirectory(Path.Combine(dir,"Nested")).FullName;
        var rule=new CleanupFolder("Тестовый кэш",dir);
        var extra=new CleanupFolder("Вложенный кэш",tail);
        var scope=folders.Items.Add(ResultTable.Row(rule,rule.Title,dir));
        string last=Path.Combine(tail,"last.tmp");
        try {
            DateTime old=DateTime.UtcNow.AddDays(-20);
            await Task.Run(()=>{
                for(int i=0;i<count-1;i++) {
                    string path=Path.Combine(dir,i+".tmp");
                    using(File.Create(path)) {}
                    File.SetLastWriteTimeUtc(path,old);
                }
                File.WriteAllText(last,"fixture");
                File.SetLastWriteTimeUtc(last,old);
                File.WriteAllText(Path.Combine(dir,"recent.tmp"),"keep");
            });
            tabs.SelectedIndex=0;
            Mark(folders,MarkMode.None);
            scope.Checked=true;
            await FindFiles();
            verify(files.Items.Count==count && files.CheckedItems.Count==0 && !removeFiles.Enabled,
                "Manual file search shows all 5007 old cache files, excludes the recent file and initially selects none");
            Mark(files,MarkMode.All);
            bool completePreview=false;
            await RemoveFiles(dialog=>{
                var grid=(TableLayoutPanel)dialog.Controls[0];
                var table=(ResultTable)grid.GetControlFromPosition(0,1);
                completePreview=table.Items.Count==count && table.Items.Cast<ListViewItem>().Any(row=>row.SubItems[1].Text==last);
                dialog.CancelButton.PerformClick();
            });
            verify(completePreview && files.CheckedItems.Count==count && File.Exists(last),
                "All 5007 selections reach the confirmation table and cancelling preserves the files and selection");
            var plan=new DiskPlan(Path.GetPathRoot(dir),DiskScope.Caches,fileCutoff);
            await Task.Run(()=>DiskReview.CollectFiles(plan,CancellationToken.None,new[]{rule,extra}));
            tabs.SelectedIndex=2;
            DisplayReview(plan);
            var category=new DiskCategoryResult(DiskScope.Caches,plan,null);
            verify(reviewRows.Items.Count==count && category.Count==count && category.Bytes==new FileInfo(last).Length && !category.Partial,
                "The volume table and overview contain all 5007 cache files and count overlapping sources once");
        } finally {
            ClearReview();
            scope.Checked=false;
            folders.Items.Remove(scope);
            folders.Items[0].Checked=true;
            Util.Under(dir,fixture);
            Directory.Delete(dir,true);
        }
    }

    async Task ExerciseRegistryChoices(string fixture,Action<bool,string> verify) {
        var fake=new FakeSystem();
        var engine=new Engine(fake,fixture,new Option[0]);
        string key=RegistryCleanup.Key(RegistryCleanup.TypedPaths);
        string label=Path.Combine(fixture,"missing.exe")+".FriendlyAppName";
        using(var host=new Form {Size=new Size(900,550),ShowInTaskbar=false}) {
            var panel=new MaintenancePanel(engine) {Dock=DockStyle.Fill};
            host.Controls.Add(panel);
            host.Show(this);
            panel.tabs.SelectedIndex=1;
            panel.registryScopes.Items.Cast<ListViewItem>().Single(r=>(string)r.Tag==RegistryCleanup.TypedPaths).Checked=true;
            try {
                await panel.FindKeys();
                verify(panel.registryResults.Summary.Contains("подходящих записей нет") && !panel.removeKeys.Enabled,
                    "A finished empty registry search has a distinct outcome and no removal action");
                const string fonts=@"HKLM:\Software\Microsoft\Windows NT\CurrentVersion\Fonts";
                verify(!panel.registryScopes.Items.Cast<ListViewItem>().Any(r=>(string)r.Tag=="Fonts"),"Read-only registry categories are absent from the scope selector");
                panel.registryScopes.Items.Cast<ListViewItem>().Single(r=>(string)r.Tag==RegistryCleanup.MuiCache).Checked=true;
                fake.Reg[fonts+"|Fixture"]=new RegData {Exists=true,Kind="String",Text=Path.Combine(fixture,"missing.otf")};
                foreach(string button in new[]{"Не сохранять","Сохранить и удалить"}) {
                    fake.Reg[key+"|url1"]=new RegData {Exists=true,Kind="String",Text="fixture"};
                    fake.Reg[RegistryCleanup.Key(RegistryCleanup.MuiCache)+"|"+label]=new RegData {Exists=true,Kind="String",Text="Подпись приложения"};
                    await panel.FindKeys();
                    panel.Mark(panel.keys,MarkMode.All);
                    bool exactPlan=false;
                    await panel.RemoveKeys(dialog=>{
                        var grid=(TableLayoutPanel)dialog.Controls[0];
                        var table=(ResultTable)grid.GetControlFromPosition(0,1);
                        exactPlan=table.Items.Count==2 && table.Items.Cast<ListViewItem>().Any(row=>row.Text==RegistryCleanup.Key(RegistryCleanup.MuiCache) &&
                            row.SubItems[1].Text==label && row.SubItems[2].Text=="Подпись приложения" && row.SubItems[3].Text.Contains("EXE"));
                        dialog.Close();
                    });
                    verify(exactPlan && fake.ReadReg(RegistryCleanup.Key(RegistryCleanup.MuiCache),label).Exists && fake.ReadReg(key,"url1").Exists &&
                        panel.keys.CheckedItems.Count==2 && !Directory.Exists(panel.registry.Backups),
                        "Closing the preview preserves selection and creates no backup before choosing: "+button);
                    await panel.RemoveKeys(dialog=>{
                        var grid=(TableLayoutPanel)dialog.Controls[0];
                        var buttons=(FlowLayoutPanel)grid.GetControlFromPosition(0,3);
                        buttons.Controls.OfType<Button>().Single(b=>b.Text==button).PerformClick();
                    });
                    verify(!fake.ReadReg(key,"url1").Exists && !fake.ReadReg(RegistryCleanup.Key(RegistryCleanup.MuiCache),label).Exists && panel.keys.Items.Count==0,
                        "Only the explicit registry choice commits deletion of history and the stale MUI label: "+button);
                    verify(fake.ReadReg(fonts,"Fixture").Exists && !panel.removeKeys.Enabled && !panel.reviewKeys.Enabled,
                        "Cleanup preserves the out-of-scope registry value and resets both actions: "+button);
                    if(button=="Не сохранять")
                        verify(!Directory.Exists(panel.registry.Backups) && panel.status.Text.Contains("без резервной копии"),
                            "The no-backup button creates no journal and reports backup-free cleanup");
                    else {
                        string copy=Directory.GetFiles(panel.registry.Backups,"*.json").Single();
                        panel.registry.Restore(copy);
                        verify(fake.ReadReg(key,"url1").Text=="fixture" && fake.ReadReg(RegistryCleanup.Key(RegistryCleanup.MuiCache),label).Text=="Подпись приложения" && panel.status.Text.Contains(copy),
                            "The save button still creates a restorable journal after a previous backup-free cleanup");
                    }
                }
            } finally {
                if(Directory.Exists(panel.registry.Backups)) {
                    foreach(string path in Directory.GetFiles(panel.registry.Backups,"*.json")) File.Delete(path);
                    Directory.Delete(panel.registry.Backups);
                }
            }
        }
    }
}
}
