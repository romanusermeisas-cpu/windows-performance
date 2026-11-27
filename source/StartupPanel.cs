using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindowsPerformance {
sealed class StartupPanel : UserControl {
    readonly StartupEntries entries;
    readonly ResultTable table=new ResultTable("Элементы автозагрузки",false,
        new[]{"Название","Область","Регистрация","Команда или файл","Источник"},200,140,210,320,380);
    readonly TextBox search=new TextBox {Width=210,AccessibleName="Поиск по автозагрузке"};
    readonly TableSelector filter=new TableSelector {Width=205,AccessibleName="Фильтр автозагрузки"};
    readonly TextBox detail=new TextBox {Dock=DockStyle.Fill,ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical,AccessibleName="Подробности записи"};
    readonly Label status=new Label {Dock=DockStyle.Fill,AutoSize=true,UseMnemonic=false};
    readonly Button change,locate,manageTask,export,stop;
    readonly FlowLayoutPanel tools,actions;
    CancellationTokenSource scan;
    StartupInventory inventory;
    bool includeTasks;
    internal bool Busy {get;private set;}
    internal bool Loaded {get {return inventory!=null;}}
    StartupEntry Selected {get {return table.SelectedItems.Count==1 ? (StartupEntry)table.SelectedItems[0].Tag : null;}}

    internal StartupPanel(StartupEntries entries) {
        this.entries=entries;Dock=DockStyle.Fill;BackColor=DesktopStyle.Canvas;ForeColor=DesktopStyle.Ink;
        detail.BackColor=DesktopStyle.Surface;detail.BorderStyle=BorderStyle.FixedSingle;
        status.BackColor=DesktopStyle.Tint;status.Padding=new Padding(8,5,8,5);
        var grid=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(15),RowCount=6,ColumnCount=1};
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize)); grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent,100)); grid.RowStyles.Add(new RowStyle(SizeType.Absolute,72));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize)); grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(grid);
        grid.Controls.Add(new Label {Text="Программы при входе в Windows",AutoSize=true,Font=new Font("Segoe UI",16,FontStyle.Bold)},0,0);
        filter.SetItems(new[]{"Все источники","Пользовательский Run","Однократный запуск","Папки Startup","Приостановленные","Повторяющиеся команды","Задачи входа и загрузки"});
        filter.SelectedIndex=0;
        tools=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true};
        tools.Controls.AddRange(new Control[]{new Label {Text="Поиск (Ctrl+F)",AutoSize=true,Margin=new Padding(2,8,2,2)},search,filter,
            Button("Обновить",async ()=>await RefreshEntries(),true),Button("Автозагрузка Windows",()=>Open("ms-settings:startupapps")),
            Button("Диспетчер задач",()=>Open(Path.Combine(Environment.SystemDirectory,"Taskmgr.exe")))});
        stop=Button("Остановить (Esc)",()=>{if(scan!=null) scan.Cancel();}); stop.Visible=false;tools.Controls.Add(stop);
        grid.Controls.Add(tools,0,1);grid.Controls.Add(table,0,2);grid.Controls.Add(detail,0,3);
        actions=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true};
        change=Button("Приостановить…",async ()=>await ChangeSelected());
        locate=Button("Показать файл",()=>{var row=Selected;if(row!=null && row.IsFolder) ExplorerSelection.Show(row.Target);});
        manageTask=Button("Открыть планировщик",()=>Open(Path.Combine(Environment.SystemDirectory,"taskschd.msc")));
        export=Button("Сохранить таблицу…",Export);
        actions.Controls.AddRange(new Control[]{change,locate,manageTask,export});
        grid.Controls.Add(actions,0,4);grid.Controls.Add(status,0,5);
        search.TextChanged+=delegate {Display();};filter.SelectedIndexChanged+=async delegate {
            if(filter.SelectedIndex==6 && !includeTasks) {includeTasks=true;await RefreshEntries();}
            else Display();
        };
        table.SelectedIndexChanged+=delegate {ShowEntry();};
        Display();
    }
    Button Button(string label,Action action,bool primary=false) {
        var b=new Button {Text=label,AutoSize=true,Height=32};
        DesktopStyle.ButtonStyle(b,primary);
        b.Click+=delegate {try {action();} catch(Exception ex) {status.Text=ex.Message;}};
        return b;
    }
    static void Open(string target) {using(Process.Start(new ProcessStartInfo(target){UseShellExecute=true})) {}}
    internal async Task RefreshEntries() {
        if(Busy) return;
        Busy=true;
        using(var cancel=new CancellationTokenSource()) {
            scan=cancel; stop.Visible=true;
            foreach(Control c in tools.Controls) if(c!=stop) c.Enabled=false;
            actions.Enabled=table.Enabled=false;
            try {
                status.Text="Чтение источников автозагрузки…";
                inventory=await Task.Run(()=>entries.Scan(includeTasks,cancel.Token));
                Display();
            } catch(OperationCanceledException) {Display();status.Text="Обзор остановлен. Нажмите «Обновить», чтобы повторить поиск.";}
              catch(Exception ex) {inventory=null;Display();status.Text=ex.Message;}
            finally {
                scan=null;Busy=false;stop.Visible=false;
                foreach(Control c in tools.Controls) c.Enabled=true;
                actions.Enabled=table.Enabled=true;
            }
        }
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key) {
        if(key==Keys.Escape && scan!=null) {scan.Cancel();return true;}
        if(!Busy && key==(Keys.Control|Keys.F)) {search.Focus();search.SelectAll();return true;}
        if(key==Keys.Escape && search.Focused && search.TextLength>0) {search.Clear();return true;}
        return base.ProcessCmdKey(ref msg,key);
    }
    bool Matches(StartupEntry r) {
        bool scope=filter.SelectedIndex==0 || (filter.SelectedIndex==1 && r.Location==StartupEntries.UserRun) ||
            (filter.SelectedIndex==2 && r.Location.EndsWith("RunOnce")) || (filter.SelectedIndex==3 && r.IsFolder) ||
            (filter.SelectedIndex==4 && r.Paused) || (filter.SelectedIndex==5 && r.Duplicate) || (filter.SelectedIndex==6 && r.IsTask);
        return scope && new[]{r.Name,r.Location,r.Status,r.Target,r.Scope}.Any(s=>s.IndexOf(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)>=0);
    }
    void Display() {
        table.BeginUpdate();
        try {
            table.Items.Clear();
            if(inventory!=null)
                table.Items.AddRange(inventory.Rows.Where(Matches).Select(r=>ResultTable.Row(r,r.Name,r.Scope,
                    r.Status+(r.Duplicate?" · повтор команды":""),r.Target,r.Location)).ToArray());
        } finally {table.EndUpdate();}
        export.Enabled=table.Items.Count>0;
        status.Text=inventory==null ? "Нажмите «Обновить» для чтения источников." :
            "Показано "+table.Items.Count+" из "+inventory.Rows.Count+". Состояние переключателей и влияние на вход доступны в средствах Windows."+
            (inventory.Issues.Count==0?"":Environment.NewLine+"Пропуски: "+inventory.Issues.Count+". "+String.Join(" · ",inventory.Issues.Take(2)));
        ShowEntry();
    }
    void ShowEntry() {
        var r=Selected;
        change.Enabled=r!=null && r.CanChange;locate.Enabled=r!=null && r.IsFolder;manageTask.Enabled=r!=null && r.IsTask;
        change.Text=r!=null && r.CanChange ? ChangeTitle(r)+"…" : "Изменить автозагрузку…";
        detail.Text=r==null ? (inventory!=null && table.Items.Count==0 ?
            (inventory.Rows.Count==0 ? "В проверенных источниках записей нет." : "Совпадений нет. Измените запрос или выберите другой источник.") :
            "Выберите строку, чтобы увидеть команду и её источник.") :
            r.Name+"   ·   "+r.Scope+Environment.NewLine+r.Target+Environment.NewLine+r.Location;
    }
    static string ChangeTitle(StartupEntry row) {
        if(row.BothPresent) return row.Saved ? "Оставить в Run" : "Завершить паузу";
        return row.Saved ? "Вернуть в Run" : "Приостановить";
    }
    internal async Task ChangeSelected(Action<Form> onPreview=null) {
        var row=Selected;
        if(Busy || row==null || !row.CanChange) return;
        var preview=new ResultTable("Изменение автозагрузки",false,new[]{"Название","Команда","Откуда","Куда"},150,300,240,240);
        preview.Items.Add(ResultTable.Row(row,row.Name,row.Target,row.Location,row.Destination));
        string prompt;
        if(row.BothPresent) prompt=row.Saved ?
            "Команда уже зарегистрирована. Удалить сохранённую копию и оставить активную запись в Run?" :
            "Копия команды уже сохранена. Удалить активную запись из Run и завершить приостановку?";
        else prompt=row.Saved ?
            "Вернуть сохранённую команду в Run текущего пользователя? Она может запускаться при следующем входе." :
            "Сохранить команду и убрать её из Run текущего пользователя? Вернуть её можно в фильтре «Приостановленные».";
        using(var dialog=ResultTable.Dialog("Предпросмотр автозагрузки",prompt,preview,ChangeTitle(row))) {
            if(onPreview!=null) dialog.Shown+=delegate {onPreview(dialog);};
            if(dialog.ShowDialog(this)!=DialogResult.OK) return;
        }
        Busy=true; Enabled=false;
        string message;
        try {await Task.Run(()=>entries.Change(row));message=row.Saved?"Команда зарегистрирована в Run.":"Команда сохранена и приостановлена.";}
        catch(Exception ex) {message=ex.Message;}
        finally {Busy=false;Enabled=true;}
        await RefreshEntries();status.Text=message+Environment.NewLine+status.Text;
    }
    void Export() {
        using(var dialog=new SaveFileDialog {Filter="Текстовая таблица|*.txt",FileName="Автозагрузка.txt"}) {
            if(dialog.ShowDialog(this)!=DialogResult.OK) return;
            var output=new StringBuilder("Название\tОбласть\tРегистрация\tКоманда или файл\tИсточник").AppendLine();
            foreach(ListViewItem item in table.Items)
                output.AppendLine(String.Join("\t",item.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s=>s.Text.Replace("\t"," ").Replace("\r"," ").Replace("\n"," "))));
            Util.SaveText(dialog.FileName,output.ToString());status.Text="Отчёт сохранён: "+dialog.FileName;
        }
    }
}
}
