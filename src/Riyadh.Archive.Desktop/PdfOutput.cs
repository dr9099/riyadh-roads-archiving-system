using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace Riyadh.Archive.Desktop;
// Render WPF's shaped Arabic pages as PDF image pages. No printer driver or external runtime required.
// This preserves visual layout; generated pages are not searchable text or PDF/A.
static class PdfOutput
{
    public static void Write(string path,FlowDocument flow,bool landscape=false)
    {
        flow.PageWidth=landscape?1122.5197:793.7008;flow.PageHeight=landscape?793.7008:1122.5197;flow.ColumnWidth=double.PositiveInfinity;
        int pixelsWide=landscape?2339:1654,pixelsHigh=landscape?1654:2339;string pageWide=landscape?"841.8898":"595.2756",pageHigh=landscape?"595.2756":"841.8898";
        var paginator=((IDocumentPaginatorSource)flow).DocumentPaginator;paginator.PageSize=new(flow.PageWidth,flow.PageHeight);paginator.ComputePageCount();
        WritePages(path,paginator.PageCount,pixelsWide,pixelsHigh,pageWide,pageHigh,i=>
        {
            using var page=paginator.GetPage(i);var drawing=new DrawingVisual();using(var ctx=drawing.RenderOpen()){ctx.DrawRectangle(Brushes.White,null,new Rect(0,0,flow.PageWidth,flow.PageHeight));ctx.DrawRectangle(new VisualBrush(page.Visual),null,new Rect(0,0,flow.PageWidth,flow.PageHeight));}
            var bitmap=new RenderTargetBitmap(pixelsWide,pixelsHigh,200,200,PixelFormats.Pbgra32);bitmap.Render(drawing);return bitmap;
        });
    }

    // One bounded decoded image at a time, rather than retaining all scans in a FlowDocument.
    public static void WriteScans(string path,IReadOnlyList<string> pages)
    {
        if(pages.Count<1||pages.Count>ScanCapture.MaxPages)throw new InvalidDataException("أرفق من صفحة واحدة إلى 200 صفحة في كل ملف PDF.");
        WritePages(path,pages.Count,1654,2339,"595.2756","841.8898",i=>
        {
            using var input=new MemoryStream(ScanCapture.ReadPage(pages[i]));
            if(input.Length>ScanCapture.MaxPageBytes)throw new InvalidDataException("حجم الصفحة أكبر من الحد المسموح.");
            var decoder=BitmapDecoder.Create(input,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None);
            var frame=decoder.Frames[0];ScanCapture.ValidateDimensions(frame);
            var width=frame.PixelWidth;var height=frame.PixelHeight;
            input.Position=0;
            var source=new BitmapImage();source.BeginInit();source.CacheOption=BitmapCacheOption.OnLoad;source.StreamSource=input;
            var scale=Math.Min(1654d/width,2339d/height);
            source.DecodePixelWidth=Math.Max(1,(int)(width*Math.Min(1,scale)));source.EndInit();source.Freeze();
            var drawing=new DrawingVisual();using(var ctx=drawing.RenderOpen())
            {
                ctx.DrawRectangle(Brushes.White,null,new Rect(0,0,1654,2339));
                var displayedWidth=width*scale;var displayedHeight=height*scale;
                ctx.DrawImage(source,new Rect((1654-displayedWidth)/2,(2339-displayedHeight)/2,displayedWidth,displayedHeight));
            }
            var bitmap=new RenderTargetBitmap(1654,2339,96,96,PixelFormats.Pbgra32);bitmap.Render(drawing);return bitmap;
        });
    }

    static void WritePages(string path,int pageCount,int pixelsWide,int pixelsHigh,string pageWide,string pageHigh,Func<int,BitmapSource> render)
    {
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                var offsets=new List<long>{0};void Ascii(string value){var bytes=Encoding.ASCII.GetBytes(value);output.Write(bytes);}void Object(int id,string body){while(offsets.Count<=id)offsets.Add(0);offsets[id]=output.Position;Ascii(id+" 0 obj\n"+body+"\nendobj\n");}
                Ascii("%PDF-1.4\n%RRArchive\n");Object(1,"<< /Type /Catalog /Pages 2 0 R >>");Object(2,"<< /Type /Pages /Count "+pageCount+" /Kids ["+string.Join(" ",Enumerable.Range(0,pageCount).Select(i=>(3+i*3)+" 0 R"))+"] >>");
                for(int i=0;i<pageCount;i++)
                {
                    var jpeg=new JpegBitmapEncoder{QualityLevel=90};jpeg.Frames.Add(BitmapFrame.Create(render(i)));using var image=new MemoryStream();jpeg.Save(image);
                    var id=3+i*3;Object(id,$"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {pageWide} {pageHigh}] /Resources << /XObject << /Im0 {id+2} 0 R >> >> /Contents {id+1} 0 R >>");
                    string content=$"q {pageWide} 0 0 {pageHigh} 0 0 cm /Im0 Do Q\n";Object(id+1,"<< /Length "+Encoding.ASCII.GetByteCount(content)+" >>\nstream\n"+content+"endstream");
                    while(offsets.Count<=id+2)offsets.Add(0);offsets[id+2]=output.Position;Ascii((id+2)+" 0 obj\n<< /Type /XObject /Subtype /Image /Width "+pixelsWide+" /Height "+pixelsHigh+" /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length "+image.Length+" >>\nstream\n");image.Position=0;image.CopyTo(output);Ascii("\nendstream\nendobj\n");
                    if(output.Length>64L*1024*1024)throw new InvalidDataException("تجاوز ملف PDF حد 64 ميجابايت؛ قسّم الصفحات إلى عدة مرفقات أو قلل دقة المسح.");
                }
                var xref=output.Position;Ascii("xref\n0 "+offsets.Count+"\n0000000000 65535 f \n");foreach(var offset in offsets.Skip(1))Ascii(offset.ToString("D10",CultureInfo.InvariantCulture)+" 00000 n \n");Ascii("trailer\n<< /Size "+offsets.Count+" /Root 1 0 R >>\nstartxref\n"+xref+"\n%%EOF\n");output.Flush(true);
            }
            File.Move(temp,path,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
