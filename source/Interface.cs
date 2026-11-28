using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindowsPerformance {
public partial class MainWindow : Form {
    readonly Engine engine;
    bool waitingForWorker;
    readonly Dictionary<string,string> searchText;
    readonly Button applyButton;
    readonly OptimizationLevels levels=new OptimizationLevels();
    readonly Label[] hardwareLines=new Label[ComputerInfo.Sections.Length];
    readonly Button hardwareDetails=new Button {Text="Подробнее…",AutoSize=true,Anchor=AnchorStyles.Right,
        Enabled=false,AccessibleName="Подробные сведения о компьютере"};
    ComputerInfo computer;
    bool readingComputer;
    readonly HashSet<string> levelPicks=new HashSet<string>(),levelOverrides=new HashSet<string>();
    bool resettingLevel;
    readonly FlowLayoutPanel settingsTools=new FlowLayoutPanel {Dock=DockStyle.Bottom,Height=40,WrapContents=true,AutoSize=true,Padding=new Padding(0,2,0,0)};
    readonly Dictionary<string,string> values=new Dictionary<string,string>();
    readonly Dictionary<string,Status> states=new Dictionary<string,Status>();
    readonly HashSet<string> picked=new HashSet<string>();
    readonly Dictionary<string,ResultTable> tables=new Dictionary<string,ResultTable>();
    readonly TabControl tabs=new TabControl {Dock=DockStyle.Fill};
    readonly TabControl sections=new TabControl {Dock=DockStyle.Fill};
    MaintenancePanel maintenance;
    StartupPanel startup;
    bool readingSettings;
    bool SecondaryBusy { get { return (maintenance!=null && maintenance.Busy) || (startup!=null && startup.Busy); } }
    readonly TextBox search=new TextBox {Width=230, AccessibleName="Поиск настроек"};
    readonly TableSelector filter=new TableSelector {AccessibleName="Фильтр состояния",Width=195};
    readonly CheckBox experiments=new CheckBox {Text="Разрешить экспериментальные изменения",AutoSize=true};
    readonly TableSelector profile=new TableSelector {AccessibleName="Набор настроек",Width=300};
    readonly TextBox detail=new TextBox {Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill,BackColor=DesktopStyle.Surface,BorderStyle=BorderStyle.FixedSingle,AccessibleName="Описание настройки"};
    readonly Label detailTitle=new Label {Dock=DockStyle.Fill,Font=new Font("Segoe UI",12,FontStyle.Bold)};
    readonly TableSelector editor=new TableSelector {AccessibleName="Целевое значение",Dock=DockStyle.Fill};
    readonly NumericUpDown custom=new NumericUpDown {Dock=DockStyle.Fill,Visible=false};
    readonly Label stateLabel=new Label {Dock=DockStyle.Fill};
    readonly TextBox status=new TextBox {Multiline=true,ReadOnly=true,Dock=DockStyle.Fill,ScrollBars=ScrollBars.Vertical,BorderStyle=BorderStyle.None,BackColor=DesktopStyle.Canvas,AccessibleName="Последнее действие"};
    readonly Label count=new Label {Dock=DockStyle.Fill,BackColor=DesktopStyle.Tint,ForeColor=DesktopStyle.Ink,TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(9,0,0,0),AccessibleName="Сводка выбора"};
    readonly FlowLayoutPanel actions=new FlowLayoutPanel {Dock=DockStyle.Fill,WrapContents=true};
    readonly FlowLayoutPanel toolbar=new FlowLayoutPanel {Dock=DockStyle.Fill,WrapContents=true};
    bool updating,editing,busy; string currentId; readonly string renderPath;
    readonly DiskReminders reminders;
    public MainWindow(Engine e,string render,bool background=false) : this(e,render,background,null) { }
    internal MainWindow(Engine e,string render,bool background,ReminderOptions preferences) {
        engine=e; renderPath=render;
        searchText=e.Options.ToDictionary(o=>o.Id,o=>String.Join(" ",o.Id,o.Title,o.Detail,o.Path,o.Name));
        foreach(Option o in e.Options) {values[o.Id]=o.Default;states[o.Id]=new Status {Available=false,Text="Проверяется..."};}
        Text="Windows Performance "+Program.ProductVersion; Icon=DesktopStyle.AppIcon; MinimumSize=new Size(1060,700);
        var area=Screen.FromControl(this).WorkingArea;
        Size=new Size(Math.Min(1360,area.Width),Math.Min(940,area.Height)); StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Segoe UI",10); AutoScaleMode=AutoScaleMode.Dpi; BackColor=DesktopStyle.Canvas;ForeColor=DesktopStyle.Ink;
        var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=6,Padding=new Padding(14,8,14,6),BackColor=DesktopStyle.Canvas};
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,147));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        foreach(float height in new[]{28f,44f,43f}) layout.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
        var settingsPage=new TabPage("Настройки системы");
        var cleanupPage=new TabPage("Анализ и очистка");
        if(render==null && !Util.Admin) {
            preferences=preferences??DiskReminders.Read(DiskReminders.PreferencesPath);
            reminders=new DiskReminders(this,()=>busy || SecondaryBusy || !Enabled,
                async ()=>{ RestoreMaintenance(); if(sections.SelectedTab==cleanupPage) await maintenance.ReviewSystemVolume(); },preferences);
        }
        settingsPage.Controls.Add(layout);
        var startupPage=new TabPage("Автозагрузка");
        sections.TabPages.AddRange(new[]{settingsPage,cleanupPage,startupPage});
        sections.SelectedIndexChanged+=async delegate {
            if(sections.SelectedTab==cleanupPage && maintenance==null) {
                maintenance=new MaintenancePanel(engine,reminders==null ? null : (Action)reminders.Configure) { Dock=DockStyle.Fill };
                cleanupPage.Controls.Add(maintenance);
            }
            if(sections.SelectedTab==startupPage) {
                if(startup==null) {
                    startup=new StartupPanel(new StartupEntries(engine.Sys,Environment.GetFolderPath(Environment.SpecialFolder.Startup),engine.CommonStartup));
                    startupPage.Controls.Add(startup);
                }
                if(!startup.Loaded) await startup.RefreshEntries();
            }
        };
        sections.Selecting+=delegate(object sender,TabControlCancelEventArgs args){args.Cancel=busy||SecondaryBusy;};
        DesktopStyle.Navigation(sections,"Разделы программы",true);
        DesktopStyle.Navigation(tabs,"Категории настроек");
        Controls.Add(sections);
        Controls.Add(DesktopStyle.Masthead(Util.Admin,ShowGuide));
        var header=new TableLayoutPanel {Dock=DockStyle.Fill,RowCount=1,ColumnCount=2,Margin=Padding.Empty,BackColor=DesktopStyle.Surface,Padding=new Padding(10,5,10,3)};
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,36));header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,64));
        header.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        header.Controls.Add(ComputerSummary(),0,0);header.Controls.Add(levels,1,0);
        layout.Controls.Add(header,0,0);
        levels.Changed+=delegate {SelectLevel();};
        profile.SetItems(new object[]{"Профиль задач: вручную","Добавить: универсальный","Добавить: для игр","Добавить: для вычислений","Добавить: экономия батареи"}); profile.SelectedIndex=0;
        filter.SetItems(new object[]{"Все доступные","Только выбранные новые","Только несовпадающие","Только совпавшие","Без экспериментов"}); filter.SelectedIndex=0;
        Button refresh=Button("Обновить состояние",170,async delegate {await Task.WhenAll(RefreshComputer(),RefreshStates(true));});
        Button clear=Button("Снять новые",115,delegate {ForgetLevel(); picked.Clear(); foreach(var p in states.Where(x=>x.Value.Done)) picked.Add(p.Key); Rebuild();});
        toolbar.AutoSize=true;
        toolbar.Margin=new Padding(0,6,0,4);
        toolbar.Controls.AddRange(new Control[]{new Label{Text="Поиск (Ctrl+F)",AutoSize=true,Padding=new Padding(0,6,0,0)},search,filter,profile,refresh,clear,experiments});
        layout.Controls.Add(toolbar,0,1);
        var split=new SplitContainer {Dock=DockStyle.Fill,Size=new Size(1280,530),Orientation=Orientation.Vertical,SplitterDistance=800,Panel1MinSize=400,Panel2MinSize=280};
        settingsTools.Controls.AddRange(ResultTable.MarkButtons(MarkVisible));
        settingsTools.Controls.Add(new Label {Text="На этой вкладке",AutoSize=true,Margin=new Padding(8,9,0,0)});
        split.Panel1.Controls.Add(tabs);
        split.Panel1.Controls.Add(settingsTools);
        string[] order={"Интерфейс","Питание","Игры и GPU","Приложения","Службы","Телеметрия","Эксперименты"};
        foreach(string name in order) {
            var page=new TabPage(name);
            var table=new ResultTable(name,true,new[]{"Настройка","Состояние","Цель","Группа","Риск"},235,108,165,133,125);
            table.ItemCheck+=CheckSetting;
            table.SelectedIndexChanged+=delegate {
                if(!updating && tabs.SelectedTab==page && table.SelectedItems.Count==1)
                    ShowDetail((string)table.SelectedItems[0].Tag);
            };
            tables.Add(name,table); page.Controls.Add(table); tabs.TabPages.Add(page);
        }
        editor.CreateTable=()=>new ResultTable("Целевое значение",false,new[]{"Вариант","Значение"},310,110);
        editor.CreateRow=item=>{
            var c=(Choice)item;
            var row=ResultTable.Row(c,c.Label,c.Value=="@custom"?"":c.Value);
            long value;
            if(Int64.TryParse(c.Value,out value)) row.SubItems[1].Tag=value;
            return row;
        };
        var right=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=7,Padding=new Padding(10,6,10,6),BackColor=DesktopStyle.Surface};
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute,36));right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));right.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detailTitle.AutoSize=true;detailTitle.Padding=new Padding(0,2,0,4);
        stateLabel.AutoSize=true;stateLabel.AutoEllipsis=true;stateLabel.MaximumSize=new Size(0,48);
        right.Controls.Add(detailTitle,0,0);
        right.Controls.Add(new Label{Text="Целевое значение",AutoSize=true,ForeColor=DesktopStyle.Muted},0,1);
        right.Controls.Add(editor,0,2); right.Controls.Add(custom,0,3); right.Controls.Add(stateLabel,0,4); right.Controls.Add(detail,0,5);
        var optionMenu=new ContextMenuStrip();
        var sourceItem=optionMenu.Items.Add("Открыть первоисточник",null,delegate {Open(engine.Get(currentId).Source);});
        var resetItem=optionMenu.Items.Add("Исходная цель каталога",null,delegate {ChangeValue(currentId,engine.Get(currentId).Default);});
        optionMenu.Items.Add("Настройки графики Windows",null,delegate {Open("ms-settings:display-advancedgraphics");});
        optionMenu.Opening+=delegate {
            sourceItem.Enabled=currentId!=null && !String.IsNullOrEmpty(engine.Get(currentId).Source);
            resetItem.Enabled=currentId!=null && !busy;
        };
        right.Controls.Add(MenuButton("Действия с настройкой",210,optionMenu),0,6);
        split.Panel2.Controls.Add(right); layout.Controls.Add(split,0,2); layout.Controls.Add(count,0,3);
        applyButton=Button("Применить выбранное…",215,async delegate {await ReviewSettings(true);},true);
        applyButton.Enabled=false;
        var fileMenu=new ContextMenuStrip();
        fileMenu.Items.Add("Сохранить конфиг",null,delegate {ExportProfile();});
        fileMenu.Items.Add("Загрузить конфиг",null,async delegate {await ImportProfile();});
        fileMenu.Items.Add(new ToolStripSeparator());
        fileMenu.Items.Add("Экспорт отчёта",null,async delegate {await ExportReport();});
        fileMenu.Items.Add("Журналы",null,delegate {OpenBackupFolder();});
        actions.Controls.AddRange(new Control[]{
            Button("Предпросмотр",145,async delegate {await ReviewSettings(false);}),
            applyButton,Button("Откатить последнее",190,async delegate{await RestoreLatest();}),
            Button("История копий",150,delegate{ShowHistory();}),MenuButton("Файлы и отчёты",165,fileMenu)
        });
        layout.Controls.Add(actions,0,4); layout.Controls.Add(status,0,5);
        status.Text="При открытии выполняется только чтение. Галочки показывают совпавшие значения. Снятие галочки не отменяет настройку — для этого используйте откат.";
        search.TextChanged+=delegate{Rebuild();};
        tabs.SelectedIndexChanged+=delegate { if(!updating) SyncDetail(); };
        KeyPreview=true;
        KeyDown+=delegate(object sender,KeyEventArgs key) {
            if(sections.SelectedTab!=settingsPage || busy) return;
            if(key.Control && key.KeyCode==Keys.F) { search.Focus();search.SelectAll();key.SuppressKeyPress=true; }
            else if(search.Focused && key.KeyCode==Keys.Escape) { search.Clear();key.SuppressKeyPress=true; }
        };
        filter.SelectedIndexChanged+=delegate{Rebuild();};
        profile.SelectedIndexChanged+=delegate {
            if(profile.SelectedIndex==0) return;
            ForgetLevel();
            string[] ids=profile.SelectedIndex==1?new[]{"transparency","animations","taskbar","capture","capturepermission","capturehistory"}:
                profile.SelectedIndex==2?new[]{"transparency","animations","taskbar","capture","capturepermission","capturehistory","gamemode","cpu_min","cpu_max","pcie"}:
                profile.SelectedIndex==3?new[]{"transparency","animations","taskbar","cpu_min","cpu_max","pcie","sleep_ac"}:
                new[]{"cpu_min_dc","cpu_max_dc","pcie_dc","disk_idle_dc","sleep_dc","display_dc"};
            foreach(string id in ids) {
                if(!states[id].Available) continue;
                Option o=engine.Get(id); values[id]=o.Default; states[id]=engine.Probe(o,o.Default);
                if(states[id].Available && (!o.Experimental||experiments.Checked))picked.Add(id);else picked.Remove(id);
            }
            Rebuild();
        };
        experiments.CheckedChanged+=delegate {
            if(!experiments.Checked) foreach(Option o in engine.Options.Where(x=>x.Experimental && !states[x.Id].Done)) picked.Remove(o.Id);
            Rebuild(); if(currentId!=null) ShowDetail(currentId);
        };
        editor.SelectedIndexChanged+=delegate {
            if(editing || currentId==null) return;
            Choice c=editor.SelectedItem as Choice;
            if(c==null) return;
            if(c.Value=="@custom") { custom.Visible=true;custom.Focus(); return; }
            ChangeValue(currentId,c.Value);
        };
        custom.ValueChanged+=delegate {if(!editing && currentId!=null && custom.Visible) ChangeValue(currentId,custom.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));};
        Func<Task> initialize=async delegate {
            await Task.WhenAll(RefreshComputer(),RefreshStates(false));
            if(IsDisposed) return;
            if(preferences!=null && preferences.LoadWarning!=null) Report(preferences.LoadWarning);
            if(renderPath!=null) {
                Rebuild(); ShowDetail("transparency");
                await Task.Delay(150);
                string dir=Path.GetDirectoryName(renderPath); if(!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await ExerciseUi(Path.Combine(dir,"ui-tests.txt"));
                status.Text="Проверка завершена. Новых изменений при открытии: 0. Настройки применяются только по вашей команде.";
                File.WriteAllText(Path.Combine(dir,"ui-state.txt"),"Profile: "+profile.SelectedIndex+" / "+profile.Text+"\r\nEditor: "+editor.SelectedIndex+" / "+editor.Text+"\r\nChecked: "+picked.Count+"\r\nDone: "+states.Count(x=>x.Value.Done)+"\r\nPending: "+Pending().Length,Encoding.UTF8);
                using(var bitmap=new Bitmap(Width,Height)){DrawToBitmap(bitmap,new Rectangle(0,0,Width,Height));bitmap.Save(renderPath,System.Drawing.Imaging.ImageFormat.Png);}
                tabs.SelectedTab=tabs.TabPages.Cast<TabPage>().First(x=>x.Text=="Телеметрия");
                SyncDetail();
                Application.DoEvents();
                using(var bitmap=new Bitmap(Width,Height)){DrawToBitmap(bitmap,new Rectangle(0,0,Width,Height));bitmap.Save(Path.Combine(dir,"telemetry-preview.png"),System.Drawing.Imaging.ImageFormat.Png);}
                Close();
            }
        };
        bool startHidden=reminders!=null && preferences.LaunchMode(background)==DesktopLaunch.Tray;
        if(startHidden) Opacity=0;
        Shown+=async delegate {
            if(startHidden) {
                Hide();
                EventHandler firstOpen=null;
                firstOpen=async delegate {
                    if(!Visible || sections.SelectedTab!=settingsPage) return;
                    VisibleChanged-=firstOpen;
                    sections.SelectedIndexChanged-=firstOpen;
                    await initialize();
                };
                VisibleChanged+=firstOpen;
                sections.SelectedIndexChanged+=firstOpen;
            } else await initialize();
        };
        if(reminders!=null) Disposed+=delegate { reminders.Dispose(); };
        FormClosing+=delegate(object sender,FormClosingEventArgs a){
            if(a.CloseReason==CloseReason.UserClosing && reminders!=null && reminders.KeepInTray && (!busy || readingSettings) && !SecondaryBusy) {
                Hide(); a.Cancel=true; return;
            }
            a.Cancel=!CanCloseWindow(()=>MessageBox.Show(this,"Закрыть окно и прекратить ожидание? Системная операция может продолжаться. Проверьте результат перед повторным запуском.",
                    "Ожидание исполнителя",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes);
        };
    }
    internal void RestoreMaintenance() {
        sections.SelectedIndex=1;
        RestoreWindow();
    }
    internal void RestoreWindow() {
        if(IsDisposed || Disposing) return;
        Opacity=1; Show();
        if(WindowState==FormWindowState.Minimized) WindowState=FormWindowState.Normal;
        Activate();
    }
    bool CanCloseWindow(Func<bool> confirmDetach) {
        if(startup!=null && startup.Busy) return false;
        if((busy && !readingSettings && !waitingForWorker) || (maintenance!=null && maintenance.Busy && !maintenance.WaitingForWorker)) return false;
        if(waitingForWorker || (maintenance!=null && maintenance.WaitingForWorker)) return confirmDetach();
        return true;
    }
    void ShowGuide() {
        string path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"README-RU.html");
        if(File.Exists(path)) Open(path);
        else MessageBox.Show(this,"Поместите README-RU.html рядом с программой, чтобы открыть инструкцию.","Справка");
    }
    static Button Button(string title,int width,Action action,bool primary=false) {
        var b=new Button{Text=title,Width=width,Height=32,Margin=new Padding(3,3,5,3)};
        DesktopStyle.ButtonStyle(b,primary);b.Click+=delegate{action();};return b;
    }
    static Button MenuButton(string title,int width,ContextMenuStrip menu) {
        Button opener=null;
        opener=Button(title+"  ▾",width,delegate {menu.Show(opener,new Point(0,opener.Height));});
        opener.AccessibleName=title;opener.AccessibleRole=AccessibleRole.ButtonMenu;
        opener.ContextMenuStrip=menu;
        opener.Disposed+=delegate {menu.Dispose();};
        return opener;
    }
    static void Open(string target) { Process.Start(new ProcessStartInfo(target){UseShellExecute=true}); }
    Control ComputerSummary() {
        var grid=new TableLayoutPanel {Dock=DockStyle.Fill,Margin=new Padding(0,0,12,0),RowCount=5,ColumnCount=2};
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute,38));
        var heading=new Panel {Dock=DockStyle.Fill,Margin=Padding.Empty};
        heading.Controls.Add(new Label {Text="Этот компьютер",AutoSize=true,Font=new Font("Segoe UI",15,FontStyle.Bold),Location=new Point(0,2)});
        DesktopStyle.ButtonStyle(hardwareDetails);
        hardwareDetails.Dock=DockStyle.Right;
        hardwareDetails.Click+=delegate {if(computer!=null) using(var dialog=ComputerDialog(computer)) dialog.ShowDialog(this);};
        heading.Controls.Add(hardwareDetails);grid.Controls.Add(heading,0,0);grid.SetColumnSpan(heading,2);
        for(int i=0;i<hardwareLines.Length;i++) {
            string section=ComputerInfo.Sections[i];
            grid.RowStyles.Add(new RowStyle(SizeType.Percent,25));
            grid.Controls.Add(new Label {Text=section,AutoSize=true,Anchor=AnchorStyles.Left,Margin=new Padding(3,0,8,0),ForeColor=DesktopStyle.Muted},0,i+1);
            var label=new Label {Dock=DockStyle.Fill,Text="Чтение…",TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true,UseMnemonic=false,AccessibleName=section};
            hardwareLines[i]=label;grid.Controls.Add(label,1,i+1);
        }
        return grid;
    }
    static Form ComputerDialog(ComputerInfo info) {
        var table=new ResultTable("Характеристики компьютера",false,new[]{"Устройство","Характеристика","Значение"},105,295,474);
        table.Items.AddRange(info.Details.Select(row=>ResultTable.Row(null,row)).ToArray());
        return ResultTable.Dialog("Сведения о компьютере","Операционная система, процессоры, модули памяти и видеоадаптеры.",table);
    }
    async Task RefreshComputer() {
        if(readingComputer) return;
        readingComputer=true;
        try {
            var snapshot=await Task.Run(()=>ComputerInfo.Read());
            if(IsDisposed || Disposing) return;
            computer=snapshot;
            for(int i=0;i<hardwareLines.Length;i++) hardwareLines[i].Text=snapshot.Summary[i];
            hardwareDetails.Enabled=true;
        } finally { readingComputer=false; }
    }
    void SetBusy(bool value) {
        busy=value;levels.Enabled=!value;actions.Enabled=!value;toolbar.Enabled=!value;tabs.Enabled=!value;settingsTools.Enabled=!value;
        if(value) { editor.Enabled=false;custom.Enabled=false; }
        else SyncDetail();
    }
    async Task RefreshStates(bool preserve,Func<IDictionary<string,string>,Task<Dictionary<string,Status>>> read=null) {
        if(busy) return;
        readingSettings=true;
        SetBusy(true);status.Text="Чтение реестра, служб, питания, задач и автозагрузки...";
        var old=new HashSet<string>(picked);
        var targets=new Dictionary<string,string>(values);
        try {
            var found=await (read==null ? Task.Run(()=>engine.ProbeAll(targets)) : read(targets));
            if(IsDisposed || Disposing) return;
            if(!preserve) ForgetLevel();
            picked.Clear();
            foreach(var entry in found) {
                states[entry.Key]=entry.Value;
                if(entry.Value.Done || preserve && old.Contains(entry.Key) && entry.Value.Available && (!engine.Get(entry.Key).Experimental || experiments.Checked)) picked.Add(entry.Key);
            }
            Rebuild();
            status.Text="Показаны настройки, доступные на этом компьютере. Галочками отмечены совпадающие значения и ваш выбор.";
        } catch(Exception ex){if(!IsDisposed && !Disposing) Report(ex.Message);}
        finally{readingSettings=false;if(!IsDisposed && !Disposing) SetBusy(false);}
    }
    bool VisibleOption(Option o) {
        Status s=states[o.Id];
        if(!s.Available) return false;
        if(!String.IsNullOrWhiteSpace(search.Text) && searchText[o.Id].IndexOf(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)<0)return false;
        switch(filter.SelectedIndex) {
            case 1:return picked.Contains(o.Id)&&s.Available&&!s.Done;
            case 2:return s.Available&&!s.Done;
            case 3:return s.Done;
            case 4:return !o.Experimental;
            default:return true;
        }
    }
    void ForgetLevel() {
        resettingLevel=true;
        try {levels.Level=0;} finally {resettingLevel=false;}
        levelPicks.Clear();levelOverrides.Clear();
    }
    void MarkManual(string id) {
        if(levels.Level>0) {levelPicks.Remove(id);levelOverrides.Add(id);}
    }
    void SelectLevel() {
        if(busy || resettingLevel) return;
        foreach(string id in levelPicks) if(!states[id].Done) picked.Remove(id);
        levelPicks.Clear();
        if(levels.Level==0) levelOverrides.Clear();
        else profile.SelectedIndex=0;
        foreach(string id in levels.Targets) {
            Option option=engine.Get(id);
            if(!levelOverrides.Contains(id) && values[id]==option.Default && states[id].Available && !states[id].Done &&
                !option.Experimental && picked.Add(id)) levelPicks.Add(id);
        }
        Rebuild();
        Report("Добавлено уровнем: "+levelPicks.Count+". Всего ожидают применения: "+Pending().Length+". Проверьте изменения в предпросмотре.");
    }
    void MarkVisible(MarkMode mode) {
        if(busy || tabs.SelectedTab==null) return;
        var visible=tables[tabs.SelectedTab.Text].Items.Cast<ListViewItem>().Select(row=>(string)row.Tag).ToArray();
        foreach(string id in visible) {
            MarkManual(id);
            if(!ResultTable.Marked(mode,picked.Contains(id))) picked.Remove(id);
            else if(CanMark(id)) picked.Add(id);
        }
        Rebuild();
    }
    bool CanMark(string id) {
        return states[id].Available && (!engine.Get(id).Experimental || experiments.Checked || states[id].Done);
    }
    void SyncDetail() {
        if(tabs.SelectedTab==null) return;
        var table=tables[tabs.SelectedTab.Text];
        var row=table.SelectedItems.Count==0 ? (table.Items.Count==0?null:table.Items[0]) : table.SelectedItems[0];
        if(row!=null) {
            if(!row.Selected) row.Selected=true;
            ShowDetail((string)row.Tag);
        } else {
            currentId=null;editing=true;
            try {
                detailTitle.Text="Подходящих настроек нет";
                detail.Text="Измените запрос или фильтр состояния.";
                stateLabel.Text="";editor.SetItems(new object[0]);editor.Enabled=false;custom.Visible=false;
            } finally { editing=false; }
        }
    }
    void Rebuild() {
        updating=true;
        try{
            var visible=engine.Options.Where(VisibleOption).ToLookup(o=>o.Tab);
            foreach(var pair in tables) {
                ResultTable table=pair.Value;
                string selected=table.SelectedItems.Count==0?null:(string)table.SelectedItems[0].Tag;
                table.BeginUpdate();
                try {
                    table.Items.Clear();
                    var rows=visible[pair.Key].Select(o=>{
                        Status state=states[o.Id];
                        string label=!state.Available?"Недоступно":state.Done?"Уже совпадает":picked.Contains(o.Id)?"Выбрано":o.Experimental?"Эксперимент":"Доступно";
                        var row=ResultTable.Row(o.Id,o.Title,label,o.ValueLabel(values[o.Id]),o.Group,o.Risk);
                        row.Name=o.Id;
                        row.Checked=picked.Contains(o.Id);
                        row.ToolTipText=o.Title+Environment.NewLine+o.Detail+Environment.NewLine+state.Text;
                        row.UseItemStyleForSubItems=false;
                        if(!SystemInformation.HighContrast) row.SubItems[1].ForeColor=!state.Available?DesktopStyle.Muted:
                            state.Done||picked.Contains(o.Id)?DesktopStyle.Accent:o.Experimental?Color.FromArgb(137,76,17):DesktopStyle.Ink;
                        return row;
                    }).ToArray();
                    table.Items.AddRange(rows);
                    if(selected!=null && table.Items.ContainsKey(selected)) table.Items[selected].Selected=true;
                } finally {table.EndUpdate();}
            }
            if(!String.IsNullOrWhiteSpace(search.Text) && tabs.SelectedTab!=null && !visible.Contains(tabs.SelectedTab.Text)) {
                var match=tabs.TabPages.Cast<TabPage>().FirstOrDefault(page=>visible.Contains(page.Text));
                if(match!=null) tabs.SelectedTab=match;
            }
            SyncDetail();
            int pending=Pending().Length;
            applyButton.Enabled=pending>0;
            count.Text="К применению: "+pending+"     ·     Совпадают: "+states.Count(x=>x.Value.Done)+"     ·     Показано: "+visible.Sum(group=>group.Count())+" из "+states.Count(x=>x.Value.Available);
        } finally{updating=false;}
    }
    void CheckSetting(object sender,ItemCheckEventArgs e) {
        if(updating || e.CurrentValue==e.NewValue) return;
        var table=(ResultTable)sender;
        string id=(string)table.Items[e.Index].Tag;
        if(busy || (e.NewValue==CheckState.Checked && !CanMark(id))) {
            e.NewValue=e.CurrentValue;
            Report(!states[id].Available?states[id].Text:"Для изменения этого пункта включите экспериментальные настройки.");
            return;
        }
        MarkManual(id);
        if(e.NewValue==CheckState.Checked) picked.Add(id); else picked.Remove(id);
        BeginInvoke((Action)(()=>{if(!IsDisposed) Rebuild();}));
    }
    void ShowDetail(string id) {
        Choice prior=editor.SelectedItem as Choice;
        bool preserveCustom=currentId==id&&custom.Visible&&prior!=null&&prior.Value=="@custom";
        currentId=id;Option o=engine.Get(id);Status s=states[id];editing=true;
        try {
            detailTitle.Text=o.Title;
            var choices=o.Choices.Where(c=>engine.SupportedValue(o,c.Value)).ToList();
            if(o.Max>o.Min) choices.Add(new Choice{Value="@custom",Label="Своё числовое значение..."});
            Choice selected=choices.FirstOrDefault(x=>x.Value==values[id]);
            var numeric=choices.FirstOrDefault(x=>x.Value=="@custom");
            editor.SetItems(choices,preserveCustom?numeric:selected??numeric);
            custom.Visible=(preserveCustom||selected==null)&&o.Max>o.Min;custom.Minimum=o.Min;custom.Maximum=Math.Max(o.Min,o.Max);
            long n;if(Int64.TryParse(values[id],out n))custom.Value=Math.Min(custom.Maximum,Math.Max(custom.Minimum,n));
            editor.Enabled=!busy&&s.Available&&(!o.Experimental||experiments.Checked);custom.Enabled=editor.Enabled;
            stateLabel.Text=(s.Done?"Уже совпадает. ":"")+s.Text;
            detail.Text=o.Detail+"\r\n\r\nКогда вступит в силу\r\n"+o.Restart+"\r\n\r\nУровень риска: "+o.Risk+
                (String.IsNullOrEmpty(o.AppliesTo)?"":"\r\n\r\nПрименимость\r\n"+o.AppliesTo)+
                "\r\n\r\nТехнические сведения\r\n"+(s.Raw??o.Path)+"\r\nЦель: "+o.ValueLabel(values[id])+
                (o.Experimental&&!experiments.Checked?"\r\n\r\nЧтобы выбрать эту настройку, разрешите экспериментальные изменения.":"");
        } finally{editing=false;}
    }
    void ChangeValue(string id,string value) {
        if(busy)return;
        MarkManual(id);
        Option o=engine.Get(id);values[id]=o.Validate(value);states[id]=engine.Probe(o,value);
        picked.Remove(id);if(states[id].Done)picked.Add(id);
        Rebuild();status.Text="Цель изменена. Отметьте пункт, чтобы добавить новое значение в применение.";
    }
    Selection[] Pending(){return engine.Options.Where(o=>picked.Contains(o.Id)&&states[o.Id].Available&&!states[o.Id].Done).Select(o=>new Selection{Id=o.Id,Value=values[o.Id]}).ToArray();}
    void Report(string message){status.Text=message;}
    static Form SettingsDialog(SettingsPlan plan,bool confirm) {
        var table=new ResultTable("Предпросмотр настроек",false,new[]{"Настройка","Сейчас","Цель","Действие","Риск","Расположение"},225,195,185,225,140,340);
        table.Items.AddRange(plan.Rows.Select(r=>ResultTable.Row(r,r.Title,r.Current,r.Target,r.Effect,r.Risk,r.Path??"")).ToArray());
        return ResultTable.Dialog(confirm?"Подтвердите изменение настроек Windows":"Предпросмотр настроек",plan.Summary,table,confirm?"Применить":null);
    }
    async Task ReviewSettings(bool confirm) {
        if(busy) return;
        Selection[] selected=Pending();
        if(selected.Length==0) { Report("Выберите хотя бы одну настройку, значение которой хотите изменить.");return; }
        bool experimental=experiments.Checked;
        bool approved=false;
        SettingsPlan plan=null;
        SetBusy(true);
        try {
            Report("Чтение текущих значений для предпросмотра…");
            plan=await Task.Run(()=>engine.Prepare(selected,experimental));
            using(var dialog=SettingsDialog(plan,confirm))
                approved=dialog.ShowDialog(this)==DialogResult.OK;
            Report(approved?"Подготовка изменений…":"Предпросмотр закрыт. Настройки не изменены.");
        } catch(Exception ex) { Report(ex.Message); }
        finally { SetBusy(false); }
        if(approved) await Worker(new Request { Action="Apply", Selected=selected, PreviewDigest=plan.Digest, ExperimentalAllowed=experimental });
    }
    async Task RestoreLatest() {
        if(busy) return;
        Request approved=null;
        SetBusy(true);
        try{
            string latest=await Task.Run(()=>engine.Latest());
            if(latest==null){Report("Нет защищённых копий для отката. Копии прежних версий доступны в истории для просмотра.");return;}
            var plan=await Task.Run(()=>engine.PrepareRestore(latest));
            var table=new ResultTable("Настройки транзакции",false,new[]{"Настройка","Цель при применении","После отката","Действие"},225,180,240,330);
            table.Items.AddRange(plan.Rows.Select(r=>ResultTable.Row(r,r.Title,r.Current,r.Target,r.Effect)).ToArray());
            using(var dialog=ResultTable.Dialog("Откат последнего применения",plan.Summary,table,"Восстановить"))
                if(dialog.ShowDialog(this)!=DialogResult.OK) return;
            approved=new Request{Action="Restore",Backup=latest,PreviewDigest=plan.Digest};
        }catch(Exception ex){Report(ex.Message);}
        finally {SetBusy(false);}
        if(approved!=null) await Worker(approved);
    }
    async Task Worker(Request request,Func<Request,Task<Result>> execute=null) {
        if(busy)return;
        SetBusy(true);UseWaitCursor=true;
        string finalMessage;
        bool completed=false;
        waitingForWorker=true;
        try {
            Report("Выполнение. Исходные значения записываются перед изменениями. Дождитесь результата.");
            var started=new Progress<int>(pid=>{
                if(waitingForWorker && !IsDisposed) Report("Исполнитель запущен (PID "+pid+"). Ожидание результата. Чтобы прекратить ожидание, закройте окно.");
            });
            Result result=await (execute==null?WorkerChannel.RunAsync(request,started):execute(request));
            if(IsDisposed) return;
            completed=result.Success;finalMessage=result.Message;
            if(!result.Success && !result.Cancelled)MessageBox.Show(this,result.Message,"Операция не завершена",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }catch(Exception ex){finalMessage="Не выполнено: "+ex.Message;}
        finally{waitingForWorker=false;if(!IsDisposed){UseWaitCursor=false;SetBusy(false);}}
        if(!IsDisposed) { await RefreshStates(!completed);Report(finalMessage); }
    }
    void ExportProfile() {
        try {
        using(var dialog=new SaveFileDialog{Filter="Конфигурация JSON|*.json",FileName="WindowsPerformance-config.json"})
            if(dialog.ShowDialog(this)==DialogResult.OK){Util.Save(dialog.FileName,new Profile{Values=values.Where(x=>states[x.Key].Available).Select(x=>new Selection{Id=x.Key,Value=x.Value}).ToArray(),Checked=picked.Where(id=>states[id].Available).ToArray()});Report("Конфигурация сохранена. Это выбранные цели, а не резервная копия исходных значений.");}
        }catch(Exception ex){Report(ex.Message);}
    }
    async Task ExportReport() {
        using(var dialog=new SaveFileDialog{Filter="Отчёт JSON|*.json|Текстовый отчёт|*.txt",FileName="WindowsPerformance-report.json"}) {
            if(dialog.ShowDialog(this)!=DialogResult.OK || busy)return;
            SetBusy(true);
            var targets=new Dictionary<string,string>(values);var selected=new HashSet<string>(picked);
            try {
                Report("Чтение текущих значений для отчёта...");
                InventoryReport report=await Task.Run(()=>engine.Inventory(targets,selected));
                if(dialog.FilterIndex==2)Util.SaveText(dialog.FileName,Engine.InventoryText(report));else Util.Save(dialog.FileName,report);
                Report("Отчёт сохранён: "+dialog.FileName);
            }catch(Exception ex){Report(ex.Message);}
            finally{SetBusy(false);}
        }
    }
    void OpenBackupFolder() {
        string folder = Directory.Exists(engine.Backups) ? engine.Backups : engine.LegacyBackups;
        if (Directory.Exists(folder)) Open(folder);
        else Report("Резервные копии появятся после первого применения настроек.");
    }
    void ShowHistory() {
        try {
            BackupInfo[] history=engine.History();
            if(history.Length==0){Report("Резервных копий пока нет. Они появляются после применения изменений.");return;}
            var table=new ResultTable("История резервных копий",false,new[]{"Дата (UTC)","Состояние","Настроек","Путь к журналу","Ошибка"},165,190,85,380,240);
            foreach(BackupInfo item in history) {
                string state=item.Status=="Applied"?"Применено":item.Status=="Restored"?"Восстановлено":item.Status=="RestoreFailed"?"Неполный откат":item.Status=="Pending"?"Применение прервано":item.Status;
                DateTimeOffset date;
                bool valid=DateTimeOffset.TryParse(item.CreatedUtc,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AssumeUniversal,out date);
                var row=ResultTable.Row(item,valid?date.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss"):item.CreatedUtc??"—",state,item.Changes.ToString(),item.Path,item.Error??"");
                row.SubItems[0].Tag=valid?date.UtcDateTime:DateTime.MinValue;
                row.SubItems[2].Tag=item.Changes;
                table.Items.Add(row);
            }
            using(var dialog=ResultTable.Dialog("История резервных копий","Откат выполняется кнопкой «Откатить последнее», по одному применению.",table))
                dialog.ShowDialog(this);
        }catch(Exception ex){Report(ex.Message);}
    }
    async Task ImportProfile(){
        if(busy)return;
        try{
            using(var dialog=new OpenFileDialog{Filter="Конфигурация JSON|*.json"}) {
                if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                Profile p=Util.Load<Profile>(dialog.FileName);
                Dictionary<string,string> loaded=engine.ProfileValues(p);
                SetBusy(true);
                Report("Чтение состояния для загруженного профиля…");
                var found=await Task.Run(()=>engine.ProbeAll(loaded));
                ForgetLevel();
                foreach(var entry in loaded)values[entry.Key]=entry.Value;
                picked.Clear();
                var selected=new HashSet<string>(p.Checked??new string[0]);
                foreach(Option o in engine.Options) {
                    states[o.Id]=found[o.Id];
                    if(!engine.SupportedValue(o,loaded[o.Id])) {
                        values[o.Id]=o.Default;
                        states[o.Id]=engine.Probe(o,o.Default);
                        selected.Remove(o.Id);
                    }
                    if(states[o.Id].Done || states[o.Id].Available && selected.Contains(o.Id) && (!o.Experimental||experiments.Checked))picked.Add(o.Id);
                }Rebuild();if(currentId!=null)ShowDetail(currentId);
                Report("Конфиг загружен без применения. Экспериментальные изменения требуют отдельного разрешения. Проверьте предпросмотр.");
            }
        }catch(Exception ex){Report(ex.Message);}
        finally{if(busy)SetBusy(false);}
    }
}
}
