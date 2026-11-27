using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindowsPerformance {
sealed partial class MaintenancePanel : UserControl {
    readonly RegistryCleanup registry;
    readonly TabControl tabs = new TabControl { Dock = DockStyle.Fill };
    readonly ResultTable folders=new ResultTable("Места поиска файлов",true,new[]{"Место поиска","Путь"},235,370){Dock=DockStyle.None,Width=635,Height=125};
    readonly ResultTable registryScopes=new ResultTable("Категории поиска в реестре",true,new[]{"Категория","Доступно","Основной раздел"},245,145,320){Dock=DockStyle.None,Width=635,Height=142};
    readonly NumericUpDown age = new NumericUpDown { Minimum = 1, Maximum = 365, Value = 7, Width = 75, AccessibleName="Минимальный возраст файла в днях" };
    readonly ListView files = Results("Категория", "Файл", "Размер");
    readonly ResultTable keys = RegistryTable(true);
    readonly CleanupResults fileResults, registryResults;
    readonly TableSelector volumes = new TableSelector { Width = 410, AccessibleName="Локальный диск" };
    readonly CheckBox priority = new CheckBox { Text = "Обычный приоритет", AutoSize = true };
    readonly TextBox diskLog = Output();
    readonly TextBox status = Output();
    readonly ProgressBar progress = new ProgressBar { Dock = DockStyle.Bottom, Height = 5, Visible = false, Style = ProgressBarStyle.Marquee };
    readonly Button markRegistryBatch, reviewKeys, removeFiles, removeKeys, analyze, optimize, map, cleanVolume, stop, up;
    readonly TabControl diskViews = new TabControl { Dock = DockStyle.Fill };
    readonly TabPage folderView = new TabPage("Папки");
    readonly TabPage fileView = new TabPage("Крупные файлы");
    readonly TabPage windowsView = new TabPage("Обслуживание тома");
    readonly Button mapLargest;
    readonly FolderTable sizes=new FolderTable();
    readonly ListView largest = Results("Файл на томе", "Размер");
    readonly Label location = new Label { AutoSize = true, Margin = new Padding(8) };
    FolderUsage shownFolder;
    SpaceUsage currentMap;
    readonly Button saveMap,openMapFolder;
    CancellationTokenSource scanning;
    bool busy, listedVolumes, marking;
    public bool Busy { get { return busy; } }
    internal bool WaitingForWorker { get; private set; }
    DateTime fileCutoff;

    public MaintenancePanel(Engine engine, Action reminders=null) {
        registry = new RegistryCleanup(engine.Sys, engine.Store);
        BackColor=DesktopStyle.Canvas;ForeColor=DesktopStyle.Ink;
        DesktopStyle.Navigation(tabs,"Области анализа");
        DesktopStyle.Navigation(diskViews,"Инструменты локального диска");
        fileResults=new CleanupResults(files,"Выберите папки и нажмите «Поиск файлов».");
        registryResults=new CleanupResults(keys,"Отметьте категории и нажмите «Поиск записей».",registry:true);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 87));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(tabs, 0, 0);
        var lastAction = new GroupBox { Text="Журнал операции", Dock=DockStyle.Fill, Padding=new Padding(5,2,5,4) };
        status.AccessibleName = "Журнал операции";
        lastAction.Controls.Add(status);
        layout.Controls.Add(lastAction, 0, 1);
        stop = ActionButton("Остановить поиск (Esc)", () => { if (scanning != null) scanning.Cancel(); });
        stop.Visible = false;
        var activity = Bar(stop, progress);
        progress.Size = new Size(150, 8);
        progress.Dock = DockStyle.None;
        progress.Margin = new Padding(8, 17, 0, 0);
        layout.Controls.Add(activity, 0, 2);
        Controls.Add(layout);
        status.Text = "Выберите категорию и начните с просмотра результатов поиска или анализа тома.";

        folders.Items.AddRange(CleanupFiles.Folders().Select(f=>ResultTable.Row(f,f.Title,f.Path)).ToArray());
        if (folders.Items.Count>0) folders.Items[0].Checked=true;
        registryScopes.Items.AddRange(RegistryCleanup.Rules.Select(rule=>ResultTable.Row(rule.Id,rule.Title,rule.CanClean?"Выборочная очистка":"Диагностика",rule.Path)).ToArray());
        volumes.CreateTable=()=>new ResultTable("Локальные диски",false,new[]{"Том","Файловая система","Свободно","Всего"},75,155,130,130);
        volumes.CreateRow=item=>{
            var v=(Volume)item;
            var row=ResultTable.SizeRow(v,2,v.Free,v.Letter,v.Format,SpaceUsage.SizeText(v.Free),SpaceUsage.SizeText(v.Total));
            row.SubItems[3].Tag=v.Total; return row;
        };
        removeFiles = ActionButton("Проверить удаление…", async () => await RemoveFiles());
        reviewKeys=ActionButton("Просмотреть выбранные…",()=>{
            using(var dialog=RegistryReviewDialog()) dialog.ShowDialog(this);
        });
        reviewKeys.Enabled=false;
        markRegistryBatch=ActionButton("Отметить до "+RegistryCleanup.MaxEntries,()=>Mark(keys,MarkMode.All,RegistryCleanup.MaxEntries));
        markRegistryBatch.Visible=false;
        removeKeys = ActionButton("Проверить удаление…", async () => await RemoveKeys());
        map = ActionButton("Карта места", async () => await AnalyzeSpace());
        mapLargest = ActionButton("Найти крупные файлы", async () => await AnalyzeSpace());
        cleanVolume = ActionButton("Категории Windows…", async () => {
            reviewScope.SelectedIndex = (int)DiskScope.Windows;
            await SearchDisk(null);
        });
        up = ActionButton("На уровень выше", () => { if (shownFolder != null && shownFolder.Parent != null) ShowFolder(shownFolder.Parent); });
        analyze = ActionButton("Анализ фрагментации", async () => await RunDisk(false));
        optimize = ActionButton("Оптимизировать", async () => await RunDisk(true));
        removeFiles.Enabled = removeKeys.Enabled = map.Enabled = mapLargest.Enabled = cleanVolume.Enabled = analyze.Enabled = optimize.Enabled = up.Enabled = false;
        files.AccessibleName = "Временные файлы для проверки";
        sizes.AccessibleName = "Папки на карте диска";
        largest.AccessibleName = "Крупнейшие файлы";
        diskLog.AccessibleName = "Отчёт Windows об обслуживании тома";

        AddPage("Windows и кэши", "Поиск временных файлов",
            Bar(folders, ScopeControls(folders,ActionButton("Поиск файлов",async ()=>await FindFiles(),true),
                Bar(new Label {Text="Старше, дней",AutoSize=true,Margin=new Padding(3,8,4,4)},age))),
            fileResults, SelectionActions(files,removeFiles));
        AddPage("Реестр","Проверка записей реестра",
            Bar(registryScopes,ScopeControls(registryScopes,ActionButton("Поиск записей",async ()=>await FindKeys(),true))),registryResults,
            SelectionActions(keys,reviewKeys,markRegistryBatch,removeKeys,
                ActionButton("Восстановить из копии…",async ()=>await RestoreKeys())));
        saveMap = ActionButton("Сохранить отчёт…", ExportMap);
        saveMap.Enabled = false;
        openMapFolder=ActionButton("Открыть папку",()=>{
            if(shownFolder==null) return;
            try {
                currentMap.CheckVolume();
                string path=CleanupFiles.CanonicalPath(shownFolder.Path);
                CleanupFiles.WithDirectories(path,()=>{
                    string explorer=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe");
                    using(System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer,"\""+path.TrimEnd('\\')+"\\.\""){
                        UseShellExecute=false,WorkingDirectory=Environment.SystemDirectory})) { }
                },true);
            } catch(Exception ex) {status.Text=ex.Message;}
        });
        openMapFolder.Enabled=false;
        var header = Bar(map, up, openMapFolder, saveMap, location);
        header.Dock = DockStyle.Top;
        folderView.Controls.Add(sizes);
        folderView.Controls.Add(header);
        var largestTools = Bar(mapLargest);
        largestTools.Dock = DockStyle.Top;
        fileView.Controls.Add(largest);
        fileView.Controls.Add(largestTools);
        var windowsTools = Bar(analyze, optimize, priority, cleanVolume);
        windowsTools.Dock = DockStyle.Top;
        windowsView.Controls.Add(diskLog);
        windowsView.Controls.Add(windowsTools);
        BuildDiskReview();
        BuildOverview();
        diskViews.TabPages.AddRange(new[] { folderView, fileView, windowsView });
        AddPathMenu(files, r => ((FileCandidate)r.Tag).Path);
        AddPathMenu(sizes, r => ((FolderUsage)r.Tag).Path);
        AddPathMenu(largest, r => r.Text);
        AddPathMenu(reviewRows, r => ((DiskItem)r.Tag).Path);
        sizes.ItemActivate += delegate {
            if (sizes.SelectedIndices.Count==1) ShowFolder((FolderUsage)sizes.Items[sizes.SelectedIndices[0]].Tag);
        };
        var configure=ActionButton("Напоминания…",()=>{ if(reminders!=null) reminders(); });
        configure.Enabled=reminders!=null;
        if(reminders==null) { configure.Text="Напоминания (обычные права)"; configure.AccessibleDescription="Доступно при запуске с обычными правами."; }
        AddPage("Локальные диски", "Анализ локального диска",
            Bar(new Label { Text="Локальный диск", AutoSize=true, Margin=new Padding(4,10,4,0) }, volumes,
                ActionButton("Обновить список", async () => await LoadVolumes()), configure), diskViews, null);

        folders.ItemCheck += delegate { if(!marking) ClearFiles(); };
        age.ValueChanged += delegate { ClearFiles(); };
        registryScopes.ItemCheck += delegate { if(!marking) ClearKeys(); };
        tabs.SelectedIndexChanged += async delegate {
            if (tabs.SelectedIndex == 2 && !listedVolumes) await LoadVolumes();
        };
        volumes.SelectedIndexChanged += delegate { VolumeChanged(); };
        files.ItemCheck += UpdateCheckedRow;
        keys.ItemCheck += UpdateCheckedRow;
    }

    static TextBox Output() {
        return new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
            BackColor=DesktopStyle.Surface,BorderStyle=BorderStyle.FixedSingle };
    }

    static ResultTable Results(string first,string second,string third) {
        return new ResultTable(first,true,new[]{first,second,third},235,395,175);
    }
    static ResultTable Results(string first,string second) {
        return new ResultTable(first,false,new[]{first,second},740,130);
    }
    Control ScopeControls(ResultTable table,Button search,Control extra=null) {
        var controls=Bar(ResultTable.MarkButtons(mode=>Mark(table,mode)));
        var panel=new FlowLayoutPanel{AutoSize=true,FlowDirection=FlowDirection.TopDown,WrapContents=false};
        if(extra!=null) panel.Controls.Add(extra);
        panel.Controls.Add(controls);
        panel.Controls.Add(search);
        return panel;
    }
    Control SelectionActions(ListView table,params Button[] actions) {
        var bar=Bar(ResultTable.MarkButtons(mode=>Mark(table,mode)));
        bar.Controls.AddRange(actions);
        return bar;
    }
    void UpdateCheckedRow(object sender, ItemCheckEventArgs change) {
        if (marking || change.NewValue == change.CurrentValue) return;
        var list=(ListView)sender;
        var results=list==files ? fileResults : registryResults;
        int delta=change.NewValue==CheckState.Checked ? 1 : -1;
        bool diagnostic=list==keys && ((RegistryFinding)list.Items[change.Index].Tag).Cleanup==null;
        UpdateCheckedCounts(list,results.SelectedCount+delta,results.SelectedDiagnostics+(diagnostic ? delta : 0));
    }
    void UpdateCheckedCounts(ListView list,int selected,int diagnostics) {
        if(list==keys) {
            registryResults.SetSelection(selected,diagnostics);
            reviewKeys.Enabled=selected>0;
            removeKeys.Enabled=selected>diagnostics;
        } else {
            fileResults.SetSelection(selected);
            removeFiles.Enabled=selected>0;
        }
    }

    static Button ActionButton(string title, Action action,bool primary=false) {
        var button = new Button { Text = title, AutoSize = true, MinimumSize = new Size(118, 34) };
        DesktopStyle.ButtonStyle(button,primary);
        button.Click += delegate { action(); };
        return button;
    }

    static FlowLayoutPanel Bar(params Control[] controls) {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        bar.Controls.AddRange(controls);
        return bar;
    }

    void AddPage(string title, string intro, Control options, Control results, Control actions) {
        var page = new TabPage(title) {BackColor=DesktopStyle.Surface};
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(new Label { Text = intro, Dock = DockStyle.Fill,Font=new Font("Segoe UI",14,FontStyle.Bold) }, 0, 0);
        grid.Controls.Add(options, 0, 1);
        grid.Controls.Add(results, 0, 2);
        if (actions != null) grid.Controls.Add(actions, 0, 3);
        page.Controls.Add(grid);
        tabs.TabPages.Add(page);
    }

    void ClearFiles() { files.Items.Clear(); fileResults.Reset(); removeFiles.Enabled = false; }
    void ClearKeys() { keys.Items.Clear(); registryResults.Reset(); reviewKeys.Enabled=removeKeys.Enabled=false; markRegistryBatch.Visible=false; }

    void Mark(ListView list, MarkMode mode,int? cleanupLimit=null) {
        marking = true;
        list.BeginUpdate();
        bool changed=false;
        int marked=0, diagnostics=0;
        try {
            foreach(ListViewItem row in list.Items) {
                bool diagnostic=list==keys && ((RegistryFinding)row.Tag).Cleanup==null;
                bool value=ResultTable.Marked(mode,row.Checked);
                if(cleanupLimit.HasValue) value=value && !diagnostic && marked<cleanupLimit.Value;
                if(value) {marked++;if(diagnostic) diagnostics++;}
                if(value==row.Checked) continue;
                row.Checked=value;
                changed=true;
            }
        }
        finally {
            list.EndUpdate();
            marking = false;
            if(list==files || list==keys) UpdateCheckedCounts(list,marked,diagnostics);
            else if(changed && list==folders) ClearFiles();
            else if(changed && list==registryScopes) ClearKeys();
        }
    }

    async Task Run(string message, Func<Task> action) {
        if (busy) return;
        busy = true;
        tabs.Enabled = false;
        progress.Visible = true;
        status.Text = message;
        try { await action(); }
        catch (OperationCanceledException) { status.Text = "Поиск остановлен. Для просмотра результатов запустите его заново."; }
        catch (Exception ex) { status.Text = "Операция прервана. " + ex.Message; }
        finally { busy = false; tabs.Enabled = true; progress.Visible = false; }
    }

    async Task RunScan(string message, Func<CancellationToken, Task> action) {
        await Run(message, async () => {
            using (var source = new CancellationTokenSource()) {
                scanning = source;
                stop.Visible = true;
                stop.Focus();
                try { await action(source.Token); }
                finally { scanning = null; stop.Visible = false; }
            }
        });
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData) {
        if (scanning != null && keyData == Keys.Escape) {
            scanning.Cancel();
            return true;
        }
        return base.ProcessCmdKey(ref message,keyData);
    }

    async Task FindFiles() {
        var selected = folders.CheckedItems.Cast<ListViewItem>().Select(i=>(CleanupFolder)i.Tag).ToArray();
        ClearFiles();
        if (selected.Length == 0) { status.Text = "Выберите хотя бы одну папку."; return; }
        fileCutoff = DateTime.UtcNow.AddDays(-(double)age.Value);
        await RunScan("Поиск временных файлов и кэшей…", async cancel => {
            FileScan scan = await Task.Run(() => CleanupFiles.Scan(selected, fileCutoff, cancel));
            cancel.ThrowIfCancellationRequested();
            files.BeginUpdate();
            try {
                files.Items.AddRange(scan.Files.Select(file => ResultTable.SizeRow(file,2,file.Info.Bytes,file.Folder.Title,file.Path,SpaceUsage.SizeText(file.Info.Bytes))).ToArray());
            } finally { files.EndUpdate(); }
            fileResults.FinishSearch("В проверенных папках подходящих файлов нет.");
            long bytes = scan.Files.Sum(f => f.Info.Bytes);
            scan.Result.Completed = scan.Files.Count;
            status.Text = (scan.Files.Count > 0 ? "Суммарный размер файлов: " + SpaceUsage.SizeText(bytes) + ". " :
                "В проверенных папках подходящих файлов нет. Можно изменить места поиска или возраст файлов. ") +
                (scan.Limited || scan.DiscoveryPartial ? "Показан неполный результат. " : "") + scan.Result.Summary("Найдено файлов");
            string note=CacheCatalog.RunningNote(scan.Files);
            if(note.Length>0) status.AppendText(Environment.NewLine+note);
        });
    }

    async Task RemoveFiles(Action<Form> onPreview=null) {
        var selected = files.CheckedItems.Cast<ListViewItem>().Select(row => (FileCandidate)row.Tag).ToArray();
        if (selected.Length == 0) { status.Text = "Отметьте файлы для удаления."; return; }
        var preview=Results("Категория","Файл","Размер");
        preview.CheckBoxes=false;
        preview.AccessibleName="Выбранные файлы";
        preview.Items.AddRange(selected.Select(f=>ResultTable.SizeRow(f,2,f.Info.Bytes,f.Folder.Title,f.Path,SpaceUsage.SizeText(f.Info.Bytes))).ToArray());
        if (ShowPlan("Удалить без корзины выбранные файлы на "+SpaceUsage.SizeText(selected.Sum(f=>f.Info.Bytes))+"?",preview,onPreview)!=DialogResult.OK) return;
        ClearFiles();
        ClearReview();
        ClearOverview();
        ClearMap();
        await Run("Удаление временных файлов…", async () => {
            var result = await Task.Run(() => Util.WithChangeLock(() => CleanupFiles.Remove(selected, fileCutoff)));
            status.Text = result.FileSummary();
        });
    }

    async Task FindKeys() {
        string[] categories=registryScopes.CheckedItems.Cast<ListViewItem>().Select(i=>(string)i.Tag).ToArray();
        ClearKeys();
        if (categories.Length == 0) { status.Text = "Выберите хотя бы одну категорию реестра."; return; }
        await RunScan("Поиск ссылок в выбранных разделах реестра…", async token => {
            var warnings=new MaintenanceResult();
            var progress=new Progress<string>(title=>{
                if(scanning!=null && scanning.Token==token && !token.IsCancellationRequested) status.Text="Проверяется категория «"+title+"»…";
            });
            var findings=await Task.Run(()=>registry.Find(categories,warnings,token,progress));
            token.ThrowIfCancellationRequested();
            keys.BeginUpdate();
            try {keys.Items.AddRange(findings.Select(RegistryRow).ToArray());}
            finally {keys.EndUpdate();}
            registryResults.FinishSearch("В проверенных разделах подходящих записей нет.");
            int available=findings.Count(r=>r.Cleanup!=null);
            status.Text="Найдено записей: "+findings.Length.ToString("N0")+". Доступно для очистки: "+available.ToString("N0")+
                ". Только диагностика: "+(findings.Length-available).ToString("N0")+".";
            markRegistryBatch.Visible=available>RegistryCleanup.MaxEntries;
            if(available>RegistryCleanup.MaxEntries) status.AppendText(" За одно подтверждение можно удалить до "+RegistryCleanup.MaxEntries+" значений.");
            if(warnings.Skipped>0) status.AppendText(Environment.NewLine+"Частичный результат. Пропущено: "+warnings.Skipped+Environment.NewLine+String.Join(Environment.NewLine,warnings.Issues));
        });
    }

    static ResultTable RegistryTable(bool checks) {
        return new ResultTable(checks ? "Найденные значения реестра" : "Выбранные значения реестра",checks,
            new[]{"Категория","Действие","Имя значения","Причина","Данные","Раздел реестра"},235,125,195,310,260,450);
    }

    static ListViewItem RegistryRow(RegistryFinding finding) {
        return ResultTable.Row(finding,RegistryCleanup.Definition(finding.Category).Title,
            finding.Cleanup==null ? "Диагностика" : "Можно удалить",finding.Label,finding.Explanation,finding.Data,finding.Location);
    }

    Form RegistryReviewDialog() {
        var table=RegistryTable(false);
        table.Items.AddRange(keys.CheckedItems.Cast<ListViewItem>().Select(row=>RegistryRow((RegistryFinding)row.Tag)).ToArray());
        return ResultTable.Dialog("Просмотр выбранных записей","Выбрано записей: "+table.Items.Count.ToString("N0")+
            ". Выделите строку, чтобы прочитать причину и полный путь в реестре.",table);
    }

    async Task RemoveKeys(Action<Form> onPreview = null) {
        var findings=keys.CheckedItems.Cast<ListViewItem>().Select(row=>(RegistryFinding)row.Tag).ToArray();
        var selected=findings.Select(f=>f.Cleanup).Where(candidate=>candidate!=null).ToArray();
        if (selected.Length == 0) { status.Text = "Для удаления отметьте значения с действием «Можно удалить»."; return; }
        if(selected.Length>RegistryCleanup.MaxEntries) {
            status.Text="К удалению выбрано "+selected.Length+". Нажмите «"+markRegistryBatch.Text+"», чтобы выбрать первую группу в текущем порядке сортировки.";
            return;
        }
        var preview=new ResultTable("Выбранные записи",false,new[]{"Раздел реестра","Имя значения","Исходные данные","Причина удаления"},420,145,290,300);
        preview.Items.AddRange(findings.Where(f=>f.Cleanup!=null).Select(f=>ResultTable.Row(f.Cleanup,RegistryCleanup.Key(f.Cleanup),
            RegistryCleanup.DisplayName(f.Cleanup),RegistryCleanup.DisplayData(f.Cleanup),f.Reason)).ToArray());
        int diagnostics=findings.Length-selected.Length;
        string note=diagnostics==0 ? "" : "Только диагностика: "+diagnostics.ToString("N0")+". Эти записи останутся в реестре. ";
        var choice=ShowPlan(note+"Удалить перечисленные в таблице значения реестра? «Не сохранять» удалит их без резервной копии. Откат этой операции через программу будет недоступен.",
            preview,onPreview,"Сохранить и удалить","Не сохранять");
        if(choice!=DialogResult.OK && choice!=DialogResult.No) return;
        bool saveBackup=choice==DialogResult.OK;
        ClearKeys();
        await Run(saveBackup ? "Сохранение копии и очистка реестра…" : "Очистка реестра без резервной копии…", async () => {
            status.Text = await Task.Run(() => registry.Remove(selected,saveBackup));
        });
    }

    async Task RestoreKeys() {
        if (!Directory.Exists(registry.Backups)) { status.Text = "Копий очистки реестра пока нет."; return; }
        string file;
        using (var dialog = new OpenFileDialog { InitialDirectory = registry.Backups, Filter = "Копия реестра|*.json" }) {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            file = dialog.FileName;
        }
        await Run("Чтение копии реестра…",async ()=>{
            var journal=await Task.Run(()=>registry.ReadBackup(file));
            var rows=journal.Entries.Where(i=>i.State=="Removed" || i.State=="Started").ToArray();
            if(rows.Length==0) {status.Text="В этой копии нет значений для восстановления.";return;}
            string fingerprint=Util.Fingerprint(journal);
            var preview=new ResultTable("Восстанавливаемые значения",false,new[]{"Раздел реестра","Имя","Тип","Сохранённые данные"},380,195,95,300);
            preview.Items.AddRange(rows.Select(i=>ResultTable.Row(i,RegistryCleanup.Key(i),RegistryCleanup.DisplayName(i),i.Before.Kind,RegistryCleanup.DisplayData(i))).ToArray());
            if(ShowPlan("Восстановить значения из копии? Конфликты с текущими значениями будут пропущены.",preview,null,"Восстановить")!=DialogResult.OK) {
                status.Text="Восстановление отменено.";return;
            }
            ClearKeys();
            status.Text=await Task.Run(()=>registry.Restore(file,fingerprint));
        });
    }

    sealed class Volume {
        public string Letter, Label, VolumeGuid, Format;
        public long Free,Total;
        public bool CanOptimize;
        public override string ToString() { return Label; }

        public static Volume Describe(DriveInfo drive) {
            try {
                string format = drive.DriveFormat;
                long free=drive.AvailableFreeSpace,total=drive.TotalSize;
                return new Volume { Format=format,Free=free,Total=total,VolumeGuid = DiskMaintenance.VolumeName(drive.Name), Letter = drive.Name.Substring(0, 2), CanOptimize = DiskMaintenance.CanOptimize(format),
                    Label = drive.Name + "   " + format + "   Свободно " + SpaceUsage.SizeText(free) +
                        " из " + SpaceUsage.SizeText(total) };
            } catch (Exception ex) { if (!CleanupFiles.ItemError(ex)) throw; return null; }
        }
    }

    void ClearMap() {
        currentMap = null;
        saveMap.Enabled = false;
        shownFolder = null;
        openMapFolder.Enabled=false;
        sizes.Display(null);
        largest.Items.Clear();
        location.Text = "Нажмите «Карта места», чтобы увидеть размеры папок.";
        up.Enabled = false;
    }

    void VolumeChanged() {
        ClearReview();
        ClearOverview();
        ClearMap();
        diskLog.Clear();
        diskViews.SelectedTab = reviewPage;
        var volume = volumes.SelectedItem as Volume;
        scanOverview.Enabled = map.Enabled = mapLargest.Enabled = cleanVolume.Enabled = searchVolume.Enabled = volume != null;
        analyze.Enabled = optimize.Enabled = priority.Enabled = volume != null && volume.CanOptimize;
        status.Text = volume == null ? "Доступных локальных томов нет." : volume.Label;
    }

    void ShowFolder(FolderUsage folder) {
        shownFolder = folder;
        openMapFolder.Enabled=true;
        up.Enabled = folder.Parent != null;
        location.Text = folder.Path + "   ·   " + folder.SizeLabel;
        if (folder.Measured) location.Text += "   ·   Учтено файлов в этой папке на " + SpaceUsage.SizeText(folder.DirectBytes);
        sizes.Display(folder);
    }

    void DisplayMap(SpaceUsage usage) {
        usage.CheckVolume();
        currentMap = usage;
        saveMap.Enabled = true;
        ShowFolder(usage.Root);
        largest.Items.AddRange(usage.Largest.Select(file => ResultTable.SizeRow(file,1,file.Bytes,file.Path,SpaceUsage.SizeText(file.Bytes))).ToArray());
        if (diskViews.SelectedTab != fileView) diskViews.SelectedTab = folderView;
        status.Text = (usage.Limited || usage.Skipped != 0 ? "Частичный результат. " : "") +
            (usage.Limited ? "Достигнут предел просмотра. " : "") + "Учтено файлов: " + usage.Files.ToString("N0") +
            ". Сумма размеров: " + SpaceUsage.SizeText(usage.Root.Bytes) + ". Пропущено объектов: " + usage.Skipped.ToString("N0") +
            ". Двойной щелчок по папке открывает её содержимое на карте.";
    }

    async Task AnalyzeSpace() {
        var volume = volumes.SelectedItem as Volume;
        if (volume == null) return;
        ClearMap();
        await RunScan("Чтение размеров папок и файлов на " + volume.Letter + "…", async cancel => {
            var usage = await Task.Run(() => SpaceUsage.Scan(DiskMaintenance.ReadyVolume(volume.Letter).Name, cancel,
                expectedVolume:volume.VolumeGuid,volumeLabel:volume.Label));
            DisplayMap(usage);
        });
    }

    async Task LoadVolumes() {
        await Run("Чтение списка локальных томов…", async () => {
            var previous = volumes.SelectedItem as Volume;
            var found = await Task.Run(() => DiskMaintenance.Volumes().Select(Volume.Describe).Where(v => v != null).ToArray());
            volumes.SetItems(found,found.FirstOrDefault(v=>previous!=null && previous.VolumeGuid==v.VolumeGuid)??found.FirstOrDefault());
            VolumeChanged();
            listedVolumes = true;
        });
    }

    async Task RunDisk(bool apply) {
        var volume = volumes.SelectedItem as Volume;
        if (volume == null) return;
        if (apply && !Confirm("Запустить оптимизацию тома " + volume.Letter + "? Windows выберет операцию по типу носителя.")) return;
        diskLog.Clear();
        bool normalPriority = priority.Checked;
        await Run("Windows обрабатывает том " + volume.Letter + "…", async () => {
            Result result;
            WaitingForWorker = true;
            var started=new Progress<int>(pid=>{
                if(WaitingForWorker && !IsDisposed) status.Text="Windows обрабатывает том "+volume.Letter+" (исполнитель PID "+pid+"). Чтобы прекратить ожидание, закройте окно.";
            });
            try { result = await WorkerChannel.RunAsync(new Request {
                Action = apply ? "DiskOptimize" : "DiskAnalyze", Drive = volume.Letter, VolumeGuid = volume.VolumeGuid, NormalPriority = normalPriority
            },started); } finally { WaitingForWorker = false; }
            if(IsDisposed) return;
            diskLog.Text = result.Message;
            diskViews.SelectedTab = windowsView;
            status.Text = result.Success ? "Операция Windows завершена. См. отчёт на вкладке." : "Операция не завершена. См. подробности на вкладке.";
        });
    }

    internal async Task Exercise(Action<bool, string> verify) {
        using(var dialog=new ReminderDialog(new ReminderOptions(),false)) {
            bool saved=false;
            dialog.Shown+=delegate {
                var layout=(TableLayoutPanel)dialog.Controls[0];
                var options=(ResultTable)layout.GetControlFromPosition(0,1);
                var marks=(FlowLayoutPanel)layout.GetControlFromPosition(0,2);
                verify(options.CheckedItems.Count==0 && !dialog.Options.Tray && !dialog.Startup,
                    "Reminder settings open with four opt-in modes and no startup registration");
                options.SortColumn(0);
                marks.Controls.OfType<Button>().First().PerformClick();
                verify(options.CheckedItems.Count==4 && dialog.Startup && dialog.Options.Weekly && dialog.Options.LowSpace,
                    "Bulk selection works on sorted reminder settings without applying them");
                marks.Controls.OfType<Button>().Last().PerformClick();
                saved=!dialog.Options.Tray && !dialog.Options.Weekly && !dialog.Startup;
                dialog.CancelButton.PerformClick();
            };
            verify(dialog.ShowDialog(this)==DialogResult.Cancel && saved,
                "Inverting all reminder flags and cancelling leaves settings untouched");
        }
        verify(tabs.TabPages.Count == 3, "Maintenance has separate file, registry and disk tabs");
        verify(age.Value == 7 && folders.CheckedItems.Count == 1 && files.Items.Count == 0 && !removeFiles.Enabled,
            "File cleanup opens without a deletion plan and defaults to seven days");
        verify(registryScopes.CheckedItems.Count==0 && keys.Items.Count == 0 && !removeKeys.Enabled,
            "Registry cleanup requires an explicit search and selection");
        verify(registryResults.Summary.Contains("Поиск записей") && fileResults.Summary.Contains("Поиск файлов"),
            "Both empty cleanup tables explain how to start their search");
        Mark(folders,MarkMode.All);
        verify(folders.CheckedItems.Count==folders.Items.Count,"All search locations can be checked together");
        Mark(folders,MarkMode.Invert);
        verify(folders.CheckedItems.Count==0,"Inverting a marked scope clears it without a scan");
        folders.Items[0].Checked=true;
        tabs.SelectedIndex = 1;
        Mark(registryScopes,MarkMode.All);Mark(registryScopes,MarkMode.None);
        verify(registryScopes.CheckedItems.Count==0 && keys.Items.Count==0,"Registry category selection and clearing never initiate a search");
        var registryFixture = new RegistryCandidate { Category=RegistryCleanup.TypedPaths, Name="url1",
            Before=new RegData { Exists=true, Kind="String", Text=@"C:\Fixture" } };
        var diagnosticFinding=new RegistryFinding {Category="Services",Path=RegistryDiagnostics.Services,
            Name="ImagePath",Data="fixture.exe",Reason="Тест"};
        keys.Items.Add(RegistryRow(diagnosticFinding));
        for(int i=0;i<=RegistryCleanup.MaxEntries;i++) {
            var item=new RegistryCandidate{Category=RegistryCleanup.TypedPaths,Name="url"+(i+1),Before=registryFixture.Before};
            keys.Items.Add(RegistryRow(RegistryFinding.ForCleanup(item)));
        }
        Mark(keys,MarkMode.All);
        verify(keys.CheckedItems.Count==RegistryCleanup.MaxEntries+2,"Select all includes registry results beyond a cleanup batch");
        bool overLimitPreview=false;
        await RemoveKeys(dialog=>{overLimitPreview=true;dialog.Close();});
        verify(!overLimitPreview && status.Text.Contains(markRegistryBatch.Text),"A selection above the eligible batch limit stops before confirmation");
        Mark(keys,MarkMode.All,RegistryCleanup.MaxEntries);
        verify(keys.CheckedItems.Count==RegistryCleanup.MaxEntries && !keys.Items[0].Checked && keys.Items[1].Checked &&
            !keys.Items[keys.Items.Count-1].Checked && registryResults.SelectedDiagnostics==0,
            "One registry batch replaces a mixed selection with the first eligible rows in display order");
        ClearKeys();
        for(int i=1;i<=9;i++) {
            var item=new RegistryCandidate{Category=RegistryCleanup.TypedPaths,Name="url"+i,Before=registryFixture.Before};
            keys.Items.Add(RegistryRow(RegistryFinding.ForCleanup(item)));
        }
        var diagnostic=keys.Items.Add(RegistryRow(diagnosticFinding));
        keys.Items.Add(RegistryRow(new RegistryFinding{Category="Fonts",Path=RegistryDiagnostics.Fonts,Name="Font",Data="font.ttf",Reason="Тест"}));
        keys.SortColumn(0);
        reviewKeys.Parent.Controls.OfType<Button>().Single(b=>b.Text=="Выбрать всё").PerformClick();
        verify(keys.CheckedItems.Count==11 && registryResults.SelectedCount==11 && registryResults.SelectedDiagnostics==2 &&
            registryResults.Summary.Contains("к удалению 9") && reviewKeys.Enabled && removeKeys.Enabled,
            "Select all checks eleven sorted findings including two diagnostic rows alongside nine eligible rows");
        Mark(keys,MarkMode.Invert);
        verify(keys.CheckedItems.Count==0 && !reviewKeys.Enabled && !removeKeys.Enabled,"Inverting all registry marks clears both actions");
        diagnostic.Checked=true;
        verify(diagnostic.Checked && reviewKeys.Enabled && !removeKeys.Enabled && registryResults.SelectedDiagnostics==1,
            "An individually selected diagnostic can be reviewed without enabling deletion");
        using(var dialog=RegistryReviewDialog()) {
            var grid=(TableLayoutPanel)dialog.Controls[0];
            var table=(ResultTable)grid.GetControlFromPosition(0,1);
            verify(table.Items.Count==1 && table.Items[0].Tag==diagnosticFinding && !table.CheckBoxes &&
                ((FlowLayoutPanel)grid.GetControlFromPosition(0,3)).Controls.Count==1,
                "Read-only review includes the selected diagnostic and offers only a close action");
        }
        var firstCandidate=keys.Items.Cast<ListViewItem>().Single(row=>((RegistryFinding)row.Tag).Name=="url1");
        firstCandidate.Checked=true;
        bool registryPreview = false;
        await RemoveKeys(dialog => {
            var grid = (TableLayoutPanel)dialog.Controls[0];
            var list = (ResultTable)grid.GetControlFromPosition(0,1);
            registryPreview = list.Items.Count==1 && list.Items[0].Text==RegistryCleanup.Key(registryFixture.Category) && list.Items[0].SubItems[1].Text=="url1" && list.Items[0].SubItems[2].Text==@"C:\Fixture" &&
                dialog.AcceptButton == dialog.CancelButton;
            list.Items[0].Selected=true;
            var full=(TextBox)grid.GetControlFromPosition(0,2);
            registryPreview=registryPreview && full.Text.Contains(registryFixture.Before.Text) &&
                ((Label)grid.GetControlFromPosition(0,0)).Text.Contains("Только диагностика: 1");
            dialog.CancelButton.PerformClick();
        });
        verify(registryPreview && keys.CheckedItems.Count==2,"Mixed confirmation lists only the exact eligible key, value and original data; cancellation retains all marks");
        firstCandidate.Checked=false;
        verify(!removeKeys.Enabled && reviewKeys.Enabled,"Unchecking the last removable row leaves only the read-only action enabled");
        Mark(keys,MarkMode.None);
        verify(registryResults.SelectedCount==0 && !reviewKeys.Enabled && !removeKeys.Enabled,"Clearing registry selection includes diagnostic rows");
        ClearKeys();
        tabs.SelectedIndex = 0;
        await LoadVolumes();
        var volume = volumes.SelectedItem as Volume;
        verify(listedVolumes && map.Enabled == (volume != null) && cleanVolume.Enabled == map.Enabled &&
            analyze.Enabled == (volume != null && volume.CanOptimize) && optimize.Enabled == analyze.Enabled,
            "Disk buttons follow local volume availability");
        verify(!sizes.CheckBoxes && !largest.CheckBoxes && !up.Enabled, "Disk map cannot select files for deletion");
        var tempRule = CleanupFiles.Folders()[0];
        string fixture = Path.Combine(tempRule.Path, "wp-ui-" + Guid.NewGuid().ToString("N"));
        string child = Path.Combine(fixture, "sample");
        string sample = Path.Combine(child, "sample.tmp");
        Directory.CreateDirectory(child);
        try {
            File.WriteAllText(sample, "sample");
            File.SetLastWriteTimeUtc(sample, DateTime.UtcNow.AddDays(-20));
            folders.Items[0].Checked=false;
            var fixtureRow=folders.Items.Add(ResultTable.Row(new CleanupFolder("Тест",fixture),"Тест",fixture));
            fixtureRow.Checked=true;
            await FindFiles();
            verify(files.Items.Count == 1 && files.CheckedItems.Count == 0 && !removeFiles.Enabled,
                "Preview leaves files unchecked and removal disabled");
            Mark(files, MarkMode.All);
            verify(removeFiles.Enabled && files.CheckedItems.Count == 1, "Explicit file selection enables removal");
            fixtureRow.Checked=false;
            verify(files.Items.Count == 0 && !removeFiles.Enabled && File.Exists(sample), "Changing scope invalidates the deletion plan");
            folders.Items.Remove(fixtureRow);
            folders.Items[0].Checked=true;
            tabs.SelectedIndex = 2;
            var candidate=CleanupFiles.Scan(new[]{new CleanupFolder("Тест",fixture)},DateTime.UtcNow.AddDays(-7)).Files.Single();
            candidate.Folder=tempRule;
            var plan=new DiskPlan(Path.GetPathRoot(sample),DiskScope.Caches,DateTime.UtcNow.AddDays(-7));
            plan.Items.Add(new DiskItem { Action=DiskAction.File, Title="Тестовый кэш", File=candidate, Path=sample, Bytes=candidate.Info.Bytes, Note="Тест" });
            DisplayReview(plan);
            verify(reviewRows.CheckedItems.Count==0 && !reviewAction.Enabled, "Disk cleanup preview opens with no selections");
            verify(reviewSummary.Text.Contains("Найдено: 1") && !emptyReview.Visible && !clearMarks.Enabled,
                "Completed disk preview shows the result count and disables clearing an empty selection");
            var mixedSizes=new DiskPlan(Path.GetPathRoot(sample),DiskScope.Caches,DateTime.UtcNow);
            mixedSizes.Items.AddRange(new[]{
                new DiskItem{Action=DiskAction.File,Title="Один",Path="B",Bytes=12,Note="Тест"},
                new DiskItem{Action=DiskAction.File,Title="Два",Path="A",Bytes=2L<<30,Note="Тест"},
                new DiskItem{Action=DiskAction.File,Title="Один",Path="C",Bytes=12000,Note="Тест"}});
            var summaryFixture=new DiskOverview(plan.Root,200,400);
            summaryFixture.Categories.Add(new DiskCategoryResult(DiskScope.Caches,mixedSizes,null));
            summaryFixture.Categories.Add(new DiskCategoryResult(DiskScope.Games,null,"Тест"));
            diskViews.SelectedTab=overviewPage;
            DisplayOverview(summaryFixture);
            overviewRows.SortColumn(2); overviewRows.SortColumn(2);
            verify(!overviewRows.CheckBoxes && overviewRows.Items.Count==2 && saveOverview.Enabled &&
                ((DiskCategoryResult)overviewRows.Items[0].Tag).Scope==DiskScope.Caches && File.Exists(sample),
                "Volume overview sorts by measured bytes, permits export and offers no cleanup action");
            overviewRows.Items[0].Selected=true;
            verify(openCategory.Enabled,"A selected overview row enables drilling into its category");
            VolumeChanged();
            verify(overview==null && overviewRows.Items.Count==0 && !saveOverview.Enabled && !openCategory.Enabled,
                "Changing volume discards even a previously sorted overview and disables its actions");
            DisplayReview(mixedSizes);
            MarkReview(MarkMode.All,"Один");
            reviewRows.SortColumn(2);
            verify(reviewRows.Items.Cast<ListViewItem>().Select(r=>((DiskItem)r.Tag).Bytes).SequenceEqual(new long[]{12,12000,2L<<30}) &&
                reviewRows.CheckedItems.Count==2,"Disk rows sort globally by raw byte size and keep their category marks");
            invertFiles.PerformClick();
            verify(reviewRows.CheckedItems.Count==1 && reviewRows.CheckedItems[0].Tag==mixedSizes.Items[1] &&
                checkedBytes==(2L<<30),"Inverting a sorted file table selects the complementary objects and updates their byte total");
            selectFiles.PerformClick();
            verify(checkedCount==3 && File.Exists(sample),"Selecting all disk files changes only the preview");
            clearMarks.PerformClick();
            verify(!reviewAction.Enabled && checkedCount==0,"Clearing a sorted disk table disables the action");
            DisplayReview(plan);
            MarkReview(MarkMode.All,"Тестовый кэш");
            verify(reviewRows.CheckedItems.Count==1 && reviewAction.Enabled && File.Exists(sample), "Marking a cache category only changes the preview selection");
            MarkReview(MarkMode.None);
            verify(reviewRows.CheckedItems.Count==0 && !reviewAction.Enabled, "Clearing category selections disables execution");
            reviewRows.Items[0].Checked=true;
            verify(reviewAction.Enabled,"Only explicit selection enables the disk action");
            verify(reviewSelection.Text.Contains("Выбрано: 1") && reviewSelection.Text.Contains(SpaceUsage.SizeText(candidate.Info.Bytes)) && clearMarks.Enabled,
                "Checkbox selection updates the count and logical size before confirmation");
            bool sawConfirmation=false;
            await ApplyReview(dialog => {
                var grid=(TableLayoutPanel)dialog.Controls[0];
                var list=(ResultTable)grid.GetControlFromPosition(0,1);
                var buttons=(FlowLayoutPanel)grid.GetControlFromPosition(0,3);
                sawConfirmation=list.Items.Count==1 && list.Items[0].SubItems[1].Text==sample && !list.CheckBoxes &&
                    buttons.Controls.OfType<Button>().Any(b=>b.Text=="Удалить без корзины") &&
                    dialog.AcceptButton==dialog.CancelButton && File.Exists(sample);
                dialog.CancelButton.PerformClick();
            });
            verify(sawConfirmation && File.Exists(sample) && diskPlan==plan, "Cancel retains the file and shows the exact selected path before any write");
            reviewScope.SelectedIndex=(int)DiskScope.Downloads;
            verify(diskPlan==null && reviewRows.Items.Count==0 && !reviewAction.Enabled,"Changing cleanup category discards the previous preview");
            verify(checkedCount==0 && !clearMarks.Enabled && emptyReview.Visible && emptyReview.Text.Contains("Найти на томе"),
                "Scope changes clear previous counts and show instructions for the next search");
            var explorerPlan=new DiskPlan(Path.GetPathRoot(sample),DiskScope.Downloads,DateTime.UtcNow.AddDays(-7));
            explorerPlan.Items.Add(plan.Items[0]);
            DisplayReview(explorerPlan);
            reviewRows.Items[0].Checked=true;
            bool handedOff=false;
            ReviewInExplorer(dialog=>dialog.CancelButton.PerformClick(),group=>handedOff=true);
            verify(!handedOff && File.Exists(sample),"Cancelling the Explorer handoff keeps the reviewed file and opens nothing");
            ReviewInExplorer(dialog=>{
                var grid=(TableLayoutPanel)dialog.Controls[0];
                var buttons=(FlowLayoutPanel)grid.GetControlFromPosition(0,3);
                buttons.Controls.OfType<Button>().Single(b=>b.DialogResult==DialogResult.OK).PerformClick();
            },group=>ExplorerSelection.ShowFiles(group,(parent,children)=>handedOff=
                group.Single()==plan.Items[0] && parent!=IntPtr.Zero && children.Length==1 && children[0]!=IntPtr.Zero));
            verify(handedOff && File.Exists(sample),"Confirmed Explorer handoff prepares native selection IDs for the exact item without removing it");
            var empty = new DiskPlan(Path.GetPathRoot(sample),DiskScope.Downloads,DateTime.UtcNow);
            DisplayReview(empty);
            verify(emptyReview.Visible && emptyReview.Text.Contains("ничего не найдено"),"Completed empty search has its own result state");
            empty.Limited=true;
            DisplayReview(empty);
            verify(emptyReview.Visible && reviewSummary.Text.Contains("Частичный") && emptyReview.Text.Contains("проверенной части"),
                "Partial scans with zero matches are distinguished from complete empty results");
            var oldFolderPlan=new DiskPlan(Path.GetPathRoot(sample),DiskScope.AppData,DateTime.UtcNow.AddDays(-90));
            oldFolderPlan.Items.Add(new DiskItem { Action=DiskAction.RemoveEmptyFolder,Title="Пустая папка",Path=fixture,Note="Удалить пустую папку" });
            DisplayReview(oldFolderPlan);
            reviewRows.Items[0].Checked=true;
            bool emptyPreview=false;
            await ApplyReview(dialog=>{
                var grid=(TableLayoutPanel)dialog.Controls[0];
                var table=(ResultTable)grid.GetControlFromPosition(0,1);
                var buttons=(FlowLayoutPanel)grid.GetControlFromPosition(0,3);
                emptyPreview=table.Items.Count==1 && table.Items[0].SubItems[1].Text==fixture && dialog.AcceptButton==dialog.CancelButton &&
                    buttons.Controls.OfType<Button>().Any(b=>b.Text=="Удалить пустую папку");
                dialog.CancelButton.PerformClick();
            });
            verify(emptyPreview && Directory.Exists(fixture),"Empty folder removal has an exact separate preview and defaults to Cancel");
            var actions = new DiskPlan(Path.GetPathRoot(sample),DiskScope.Windows,DateTime.UtcNow);
            actions.Items.Add(new DiskItem { Action=DiskAction.WindowsDialog, Title="Категория", Path=actions.Root, Note="Открыть окно Windows" });
            actions.Items.Add(new DiskItem { Action=DiskAction.DisableHibernate, Title="Гибернация", Path=actions.Root, Note="Отключить гибернацию" });
            actions.Items.Add(new DiskItem { Action=DiskAction.Information, Title="Корзина", Path=actions.Root, Note="Корзина пуста" });
            DisplayReview(actions);
            verify(!selectFiles.Enabled && !invertFiles.Enabled,"Bulk actions stay disabled for mutually exclusive Windows actions");
            // Earlier size sorting remains active, so find objects by identity.
            var firstAction=reviewRows.Items.Cast<ListViewItem>().Single(r=>r.Tag==actions.Items[0]);
            var otherAction=reviewRows.Items.Cast<ListViewItem>().Single(r=>r.Tag==actions.Items[1]);
            var information=reviewRows.Items.Cast<ListViewItem>().Single(r=>r.Tag==actions.Items[2]);
            firstAction.Checked=true;
            otherAction.Checked=true;
            information.Checked=true;
            verify(reviewRows.CheckedItems.Count==1 && checkedCount==1 && reviewAction.Text=="Проверить действие…" && status.Text=="Корзина пуста",
                "Information rows and a second system action cannot enter the active selection");
            reviewScope.SelectedIndex=(int)DiskScope.Caches;
            DisplayReview(plan); reviewRows.Items[0].Checked=true;
            await ApplyReview(dialog => {
                var grid=(TableLayoutPanel)dialog.Controls[0];
                var bar=(FlowLayoutPanel)grid.GetControlFromPosition(0,3);
                bar.Controls.OfType<Button>().Single(b=>b.DialogResult==DialogResult.OK).PerformClick();
            });
            verify(!File.Exists(sample) && diskPlan==null && !reviewAction.Enabled, "Confirmed disk cleanup removes the previewed fixture and consumes its plan");
            await LoadVolumes();
            File.WriteAllText(sample,"sample");
            var wide=new FolderUsage(fixture,null);
            for(int i=0;i<=600;i++) wide.Children.Add(new FolderUsage(Path.Combine(fixture,"dir"+i),wide){Measured=true,Bytes=i});
            ShowFolder(wide);
            sizes.SortColumn(1);sizes.SortColumn(1);
            verify(sizes.VirtualListSize==601 && ((FolderUsage)sizes.Items[0].Tag).Bytes==600 &&
                ((FolderUsage)sizes.Items[600].Tag).Bytes==0,"Folder sorting includes all 601 siblings and retrieves rows on demand");
            DisplayMap(SpaceUsage.Scan(fixture, CancellationToken.None));
            verify(sizes.Items.Count == 1 && largest.Items.Count == 1, "Map shows folder totals and largest files");
            ShowFolder((FolderUsage)sizes.Items[0].Tag);
            up.PerformClick();
            verify(shownFolder.Path == fixture && !up.Enabled && openMapFolder.Enabled, "Folder navigation returns to the map root");
            VolumeChanged();
            verify(sizes.Items.Count == 0 && largest.Items.Count == 0 && shownFolder == null && !openMapFolder.Enabled, "Changing volume clears both map views");
            await RunScan("Проверка отмены", token => {
                var message = new Message();
                verify(Busy && stop.Visible && ProcessCmdKey(ref message,Keys.Escape) && token.IsCancellationRequested,
                    "Escape cancels an active search while disk controls are disabled");
                token.ThrowIfCancellationRequested();
                return Task.FromResult(0);
            });
            verify(!Busy && !stop.Visible && tabs.Enabled, "Cancelled scan restores the interface");
            await ExerciseRegistryChoices(fixture,verify);
            await ExerciseLargeCache(fixture,verify);
        } finally {
            File.Delete(sample);
            Directory.Delete(child);
            Directory.Delete(fixture);
        }
        for (int i = 0; i < tabs.TabPages.Count; i++) {
            tabs.SelectedIndex = i;
            var grid = (TableLayoutPanel)tabs.SelectedTab.Controls[0];
            grid.PerformLayout();
            var scopeBar=(FlowLayoutPanel)grid.GetControlFromPosition(0,1);
            verify(scopeBar.Controls.Cast<Control>().All(c=>c.Right<=scopeBar.ClientSize.Width && c.Bottom<=scopeBar.ClientSize.Height),
                "Scope controls fit the minimum window width: "+tabs.SelectedTab.Text);
            var actionBar = (FlowLayoutPanel)grid.GetControlFromPosition(0, i==2 ? 1 : 3);
            verify(actionBar.Controls.Cast<Control>().All(c => c.Bottom <= actionBar.ClientSize.Height && c.Right <= actionBar.ClientSize.Width),
                "Maintenance action buttons fit at minimum window size: " + tabs.SelectedTab.Text);
        }
        tabs.SelectedIndex = 2;
        diskViews.SelectedTab=reviewPage;
        PerformLayout();
        verify(diskViews.TabPages[0]==reviewPage && windowsView.Contains(optimize) && !reviewPage.Contains(optimize) &&
            folderView.Contains(map) && fileView.Contains(mapLargest), "Cleanup, space analysis and disk maintenance expose their own actions");
        verify(reviewRows.Columns.Cast<ColumnHeader>().Sum(c=>c.Width)<=reviewRows.ClientSize.Width && reviewRows.AccessibleName.Length>0 &&
            volumes.AccessibleName.Length>0 && reviewScope.AccessibleName.Length>0,"Disk preview fits all four columns and names controls for accessibility");
        if (volumes.Items.Count > 0) {
            await ReviewSystemVolume();
            verify(overview!=null && diskViews.SelectedTab==overviewPage && overviewRows.Items.Count==DiskOverview.Titles.Length &&
                diskPlan==null && !reviewAction.Enabled && overview.Root==Path.GetPathRoot(Environment.SystemDirectory),
                "Opening a reminder runs a fresh read-only system-volume overview across every category");
            overviewRows.Items.Cast<ListViewItem>().Single(r=>((DiskCategoryResult)r.Tag).Scope==DiskScope.Windows).Selected=true;
            await OpenOverviewCategory();
            verify(reviewScope.SelectedIndex==(int)DiskScope.Windows && diskViews.SelectedTab==reviewPage && diskPlan!=null && diskPlan.Items.Any(r=>r.Action==DiskAction.WindowsDialog) &&
                reviewRows.CheckedItems.Count==0 && !reviewAction.Enabled, "System cleanup presents the selected volume for review without starting Windows tools");
        }
    }

    bool Confirm(string message) {
        return MessageBox.Show(this, message, "Анализ и очистка", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }
}
}
