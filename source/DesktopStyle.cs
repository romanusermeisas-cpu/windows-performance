using System;
using System.Drawing;
using System.Windows.Forms;

namespace WindowsPerformance {
static class DesktopStyle {
    static Color Tone(int red,int green,int blue,Color contrast) {
        return SystemInformation.HighContrast ? contrast : Color.FromArgb(red,green,blue);
    }
    internal static Color Ink { get { return Tone(22,48,61,SystemColors.WindowText); } }
    internal static Color Muted { get { return Tone(67,91,103,SystemColors.WindowText); } }
    internal static Color Canvas { get { return Tone(239,245,246,SystemColors.Control); } }
    internal static Color Surface { get { return SystemColors.Window; } }
    internal static Color Accent { get { return Tone(0,106,96,SystemColors.Highlight); } }
    internal static Color Tint { get { return Tone(220,244,239,SystemColors.Control); } }
    internal static Color Line { get { return Tone(171,190,196,SystemColors.WindowFrame); } }
    static Color Mast { get { return Tone(19,42,56,SystemColors.Control); } }
    static Color MastText { get { return Tone(245,252,253,SystemColors.ControlText); } }
    internal static readonly Icon AppIcon=new Icon(typeof(DesktopStyle).Assembly.GetManifestResourceStream("WindowsPerformance.ico"));

    internal static void ButtonStyle(Button button,bool primary=false) {
        if(SystemInformation.HighContrast) return;
        button.FlatStyle=FlatStyle.Flat;
        button.FlatAppearance.BorderColor=primary ? Accent : Line;
        button.BackColor=primary ? Accent : Surface;
        button.ForeColor=primary ? Color.White : Ink;
        button.FlatAppearance.MouseOverBackColor=primary ? Color.FromArgb(0,87,79) : Tint;
        if(primary) {
            Action sync=delegate {
                button.BackColor=button.Enabled ? Accent : Canvas;
                button.ForeColor=button.Enabled ? Color.White : SystemColors.GrayText;
                button.FlatAppearance.BorderColor=button.Enabled ? Accent : Line;
            };
            button.EnabledChanged+=delegate { sync(); };
            sync();
        }
    }

    internal static Control Masthead(bool elevated,Action help) {
        var bar=new TableLayoutPanel {Dock=DockStyle.Top,Height=50,Padding=new Padding(16,0,16,0),
            Margin=Padding.Empty,ColumnCount=4,RowCount=1,BackColor=Mast,ForeColor=MastText};
        bar.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,44));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var mark=new Panel {Dock=DockStyle.Fill,Margin=Padding.Empty};
        mark.Paint+=delegate(object sender,PaintEventArgs e) {
            int size=Math.Min(mark.ClientSize.Width,mark.ClientSize.Height)*3/4;
            if(size>0) e.Graphics.DrawIcon(AppIcon,new Rectangle(0,(mark.Height-size)/2,size,size));
        };
        bar.Controls.Add(mark,0,0);
        bar.Controls.Add(new Label {Text="Windows Performance",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,
            Font=new Font("Segoe UI",15,FontStyle.Bold),UseMnemonic=false},1,0);
        bar.Controls.Add(new Label {Text=elevated ? "Права администратора" : "Обычные права",
            Anchor=AnchorStyles.Right,AutoSize=true,Margin=new Padding(8,0,20,0)},2,0);
        var guide=new Button {Text="Справка",AutoSize=true,Anchor=AnchorStyles.Right};
        if(!SystemInformation.HighContrast) {
            guide.FlatStyle=FlatStyle.Flat;guide.BackColor=Mast;guide.ForeColor=MastText;
            guide.FlatAppearance.BorderColor=Color.FromArgb(96,124,139);
        }
        guide.Click+=delegate {help();};
        bar.Controls.Add(guide,3,0);
        return bar;
    }

    internal static void Navigation(TabControl tabs,string name,bool main=false) {
        tabs.AccessibleName=name;
        tabs.Padding=main ? new Point(18,6) : new Point(7,4);
        if(SystemInformation.HighContrast) return;
        tabs.DrawMode=TabDrawMode.OwnerDrawFixed;
        tabs.DrawItem+=delegate(object sender,DrawItemEventArgs e) {
            var page=tabs.TabPages[e.Index];
            bool selected=page==tabs.SelectedTab;
            var bounds=e.Bounds;
            using(var background=new SolidBrush(selected ? Tint : Surface)) e.Graphics.FillRectangle(background,bounds);
            TextRenderer.DrawText(e.Graphics,page.Text,e.Font,bounds,selected ? Accent : Ink,
                TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix);
            if(selected) {
                using(var stripe=new SolidBrush(Accent)) e.Graphics.FillRectangle(stripe,bounds.Left,bounds.Bottom-3,bounds.Width,3);
                if((e.State&DrawItemState.Focus)!=0) ControlPaint.DrawFocusRectangle(e.Graphics,Rectangle.Inflate(bounds,-4,-4),Ink,Tint);
            }
        };
    }
}
}
