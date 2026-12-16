using System.Windows;
namespace Riyadh.Archive.Desktop;
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if(e.Args.Length==2&&e.Args[0]=="--verify-standalone")
        {
            Shutdown(StandaloneVerifier.Run(System.IO.Path.GetFullPath(e.Args[1])));return;
        }
        EventManager.RegisterClassHandler(typeof(Window),FrameworkElement.LoadedEvent,new RoutedEventHandler((sender,args)=>
        {
            if(sender is not Window window||!ReferenceEquals(args.OriginalSource,window))return;
            // Implicit Window styles do not apply automatically to every derived window type.
            if(window.ReadLocalValue(FrameworkElement.StyleProperty)==DependencyProperty.UnsetValue)
                window.SetResourceReference(FrameworkElement.StyleProperty,typeof(Window));
            var area=SystemParameters.WorkArea;
            window.MinWidth=Math.Min(window.MinWidth,area.Width);window.MinHeight=Math.Min(window.MinHeight,area.Height);
            if(!double.IsNaN(window.Width))window.Width=Math.Min(window.Width,area.Width);
            if(!double.IsNaN(window.Height))window.Height=Math.Min(window.Height,area.Height);
            if(!double.IsNaN(window.Left))window.Left=Math.Clamp(window.Left,area.Left,Math.Max(area.Left,area.Right-window.ActualWidth));
            if(!double.IsNaN(window.Top))window.Top=Math.Clamp(window.Top,area.Top,Math.Max(area.Top,area.Bottom-window.ActualHeight));
        }));
        if(e.Args.Length==4&&e.Args[0]=="--scan-twain"&&int.TryParse(e.Args[2],out var parentId)&&long.TryParse(e.Args[3],out var parentStarted))
        {
            MainWindow=new TwainScanWindow(System.IO.Path.GetFullPath(e.Args[1]),parentId,parentStarted);
            MainWindow.Show();
            return;
        }
        if(e.Args.Length==2&&e.Args[0]=="--verify-template-exports")
        {
            var directory=System.IO.Path.GetFullPath(e.Args[1]);System.IO.Directory.CreateDirectory(directory);
            foreach(var template in Riyadh.Archive.Core.TemplateRules.Defaults().Templates)
            {
                var d=new Riyadh.Archive.Core.ArchiveDocument{Kind=template.Kind,Title=template.Name,Number="TEST-001",Project="مشروع اختبار",Person="صاحب طلب تجريبي",Subject="اختبار النموذج",Justification="بيانات مصطنعة للتحقق فقط",DocumentDate=new DateTime(2026,11,25)};
                Riyadh.Archive.Core.TemplateRules.Apply(d,template);
                foreach(var field in d.CustomFields)field.Value="قيمة اختبار";
                d.Lines.Add(new(){Item="بند اختبار",Unit="وحدة",Amount=125.50m,Requested=10,Received=12});
                Riyadh.Archive.Core.TemplateRules.ValidateDocument(d,true);
                DocumentOutput.WriteDocument(System.IO.Path.Combine(directory,template.Id+".xlsx"),d);
                DocumentOutput.Pdf(System.IO.Path.Combine(directory,template.Id+".pdf"),d);
            }
            Shutdown(0);return;
        }
        if (e.Args.Length == 2 && e.Args[0] == "--verify-export")
        {
            var d = new Riyadh.Archive.Core.ArchiveDocument { Title = "اختبار تصدير", Project = "مشروع اختبار", Number = "=1+1", Calculation = Riyadh.Archive.Core.CalculationMode.LocalArithmetic,Tax=Riyadh.Archive.Core.TaxMode.Inclusive };
            d.Lines.Add(new() { Item = "صمام 300 مم", Requested = 146, Received = 284, Amount = 9808.04m });
            d.Layout.FontFamily="Tahoma";d.Layout.FontSize=14;
            d.Layout.Blocks.Add(new(){Kind=Riyadh.Archive.Core.LayoutBlockKind.Text,Title="ملاحظات إضافية",Text="نص مخصص لهذا المستند فقط، مع حفظ بيانات الأرشفة الأساسية.",Bold=true,Alignment=Riyadh.Archive.Core.LayoutAlignment.Center});
            d.Layout.Blocks.Add(new(){Kind=Riyadh.Archive.Core.LayoutBlockKind.Table,Title="جدول مخصص",Columns=["البيان","القيمة"],Rows=[["اختبار النص الآمن","=SUM(A1:A2)"],["تجربة عربية","قيمة مدخلة يدوياً"]]});
            DocumentOutput.WriteDocument(System.IO.Path.GetFullPath(e.Args[1]), d);
            DocumentOutput.Pdf(System.IO.Path.ChangeExtension(System.IO.Path.GetFullPath(e.Args[1]),".pdf"),d);
            Shutdown(0); return;
        }
        base.OnStartup(e);
        if(MainWindow is null){MainWindow=new WelcomeWindow();MainWindow.Show();}
    }
}
