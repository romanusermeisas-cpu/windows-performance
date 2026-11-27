using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace WindowsPerformance {
sealed class OptimizationLevels : UserControl {
    static readonly string[] Names={"Ручной","Лёгкий","Умеренный","Интенсивный","Игровой","Максимум"};
    static readonly string[] Descriptions={
        "Вы отмечаете настройки самостоятельно.",
        "Отключает прозрачность и анимацию окон.",
        "Также убирает анимацию панели задач и включает спящие вкладки Edge.",
        "Также отключает предзапуск и фоновую работу Edge и запись прошлых моментов Game Bar.",
        "Также включает игровой режим Windows и отключает захват экрана через Game Bar.",
        "Внимание! Цель от сети — минимум CPU 100 % и отключение энергосбережения PCI Express. Возможны рост нагрева и расхода энергии."
    };
    static readonly string[][] Additions={new string[0],new[]{"transparency","animations"},
        new[]{"taskbar","edge_sleep"},new[]{"edge_start","edge_background","capturehistory"},
        new[]{"gamemode","capture","capturepermission"},new[]{"cpu_min","cpu_max","pcie"}};
    static readonly Color WarningColor=Color.FromArgb(170,32,45);
    readonly TrackBar slider=new TrackBar {Minimum=0,Maximum=Names.Length-1,LargeChange=1,SmallChange=1,TickFrequency=1,
        Dock=DockStyle.Fill,Margin=Padding.Empty,AutoSize=false,AccessibleName="Уровень оптимизации"};
    readonly Button[] labels=new Button[Names.Length];
    readonly Bitmap idleMax,warningIcon;
    readonly Label hint=new Label {Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,UseMnemonic=false,
        AccessibleName="Описание уровня оптимизации"};
    internal event EventHandler Changed;
    internal int Level {get {return slider.Value;} set {slider.Value=value;}}
    internal string[] Targets {get {return Additions.Take(Level+1).SelectMany(group=>group).ToArray();}}

    internal OptimizationLevels() {
        Dock=DockStyle.Fill;
        int columns=Names.Length*2;
        var grid=new TableLayoutPanel {Dock=DockStyle.Fill,RowCount=4,ColumnCount=columns,Margin=Padding.Empty,Padding=Padding.Empty};
        for(int i=0;i<columns;i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/columns));
        foreach(int height in new[]{22,46,23}) grid.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        var title=new Label {Text="Уровень оптимизации",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,ForeColor=DesktopStyle.Muted};
        grid.Controls.Add(title,0,0);grid.SetColumnSpan(title,columns);
        warningIcon=WarningIcon();
        for(int i=0;i<Names.Length;i++) {
            int index=i;
            var button=new Button {Text=Names[i],Image=IconFor(i),ImageAlign=ContentAlignment.TopCenter,Font=SystemFonts.MessageBoxFont,
                TextAlign=ContentAlignment.BottomCenter,FlatStyle=FlatStyle.Flat,UseVisualStyleBackColor=true,
                Dock=DockStyle.Fill,Padding=new Padding(0,3,0,2),Margin=new Padding(1,0,1,0),AccessibleName="Уровень "+(i+1)+" из "+Names.Length+" · "+Names[i]};
            button.FlatAppearance.BorderSize=0;button.Click+=delegate {Level=index;};
            grid.Controls.Add(button,i*2,1);grid.SetColumnSpan(button,2);labels[i]=button;
        }
        idleMax=(Bitmap)labels[slider.Maximum].Image;
        grid.Controls.Add(slider,1,2);grid.SetColumnSpan(slider,columns-2);
        grid.Controls.Add(hint,0,3);grid.SetColumnSpan(hint,columns);Controls.Add(grid);
        slider.ValueChanged+=delegate {ShowLevel();if(Changed!=null) Changed(this,EventArgs.Empty);};
        ShowLevel();
    }
    static Bitmap IconFor(int level) {
        var image=new Bitmap(22,16);
        using(var g=Graphics.FromImage(image)) {
            if(level==0) {
                for(int i=0;i<3;i++) {int y=3+i*5;g.DrawLine(SystemPens.ControlText,1,y,14,y);g.FillRectangle(SystemBrushes.ControlText,3+(i%2)*6,y-2,3,5);}
            } else for(int i=0;i<Names.Length-1;i++) {
                int height=3+i*2;var bounds=new Rectangle(i*4+1,14-height,2,height);
                if(i<level) g.FillRectangle(SystemBrushes.ControlText,bounds);
                else g.DrawRectangle(SystemPens.GrayText,bounds);
            }
        }
        return image;
    }
    static Bitmap WarningIcon() {
        var image=new Bitmap(22,16);
        using(var g=Graphics.FromImage(image))
        using(var fill=new SolidBrush(SystemInformation.HighContrast ? SystemColors.WindowText : WarningColor))
        using(var mark=new SolidBrush(SystemInformation.HighContrast ? SystemColors.Window : Color.White)) {
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillPolygon(fill,new[]{new Point(11,0),new Point(21,15),new Point(1,15)});
            g.FillRectangle(mark,10,5,2,5);g.FillRectangle(mark,10,12,2,2);
        }
        return image;
    }
    void ShowLevel() {
        bool maximum=Level==slider.Maximum;
        bool useRed=maximum && !SystemInformation.HighContrast;
        Color selectedBackground=useRed ? Color.FromArgb(255,241,242) : DesktopStyle.Tint;
        labels[slider.Maximum].Image=maximum ? warningIcon : idleMax;
        for(int i=0;i<labels.Length;i++) {
            labels[i].FlatAppearance.BorderSize=i==Level?1:0;
            labels[i].FlatAppearance.BorderColor=useRed && i==Level ? WarningColor : DesktopStyle.Accent;
            labels[i].BackColor=i==Level?selectedBackground:DesktopStyle.Surface;
            labels[i].ForeColor=useRed && i==Level ? WarningColor : DesktopStyle.Ink;
        }
        hint.ForeColor=useRed ? WarningColor : DesktopStyle.Ink;
        hint.BackColor=useRed ? selectedBackground : DesktopStyle.Surface;
        hint.Text=Descriptions[Level];slider.AccessibleDescription=Names[Level]+". "+hint.Text;
    }
    protected override void Dispose(bool disposing) {
        if(disposing && !IsDisposed) {
            for(int i=0;i<labels.Length;i++) {
                var image=labels[i].Image;labels[i].Image=null;
                if(i<slider.Maximum && image!=null) image.Dispose();
            }
            idleMax.Dispose();warningIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
}
