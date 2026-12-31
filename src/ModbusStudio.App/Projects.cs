using Microsoft.Win32;
using ModbusStudio.Core;
using ModbusStudio.Infrastructure;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ModbusStudio.App;

public partial class MainWindow
{
    const string ProjectFilter = "Modbus Studio 项目 (*.mbproj)|*.mbproj";
    const string TemplateFilter = "Modbus Studio 设备模板 (*.mbdev)|*.mbdev";
    record DocumentFile(string Kind,int Version,Page[] Pages);
    string? projectPath;
    string baseline = "";
    bool localWorkspace;

    void SetProject(string? path)
    {
        projectPath=path;
        baseline=JsonSerializer.Serialize(SavePages());
        ProjectLabel.Text=path==null ? "本地工作区" : Path.GetFileName(path);
        ProjectLabel.ToolTip=path;
        Title="Modbus Studio · "+ProjectLabel.Text;
    }

    void ProjectMenu(object sender,RoutedEventArgs e)
    {
        var button=(Button)sender;
        var menu=button.ContextMenu;
        menu.PlacementTarget=button;
        menu.Placement=PlacementMode.Bottom;
        menu.IsOpen=true;
    }

    static void Validate(DocumentFile doc,string kind)
    {
        if (doc.Kind!=kind || doc.Version!=1 || doc.Pages is not {Length: >0 and <=128})
            throw new InvalidDataException("文件类型、版本或标签数量无效（最多 128 个标签）。");
        var ids=new HashSet<string>();
        var names=new HashSet<string>();
        foreach (var page in doc.Pages)
        {
            if (page==null || string.IsNullOrWhiteSpace(page.Id) || page.Id.Length>64 ||
                page.Id is "tree" or "monitor" || !ids.Add(page.Id) ||
                string.IsNullOrWhiteSpace(page.Label) || page.Label.Length>24 || !names.Add(page.Label) ||
                page.Options is not {Length:15} || page.Options.Any(s=>s==null || s.Length>1024) ||
                page.Points==null || page.Points.Any(p=>p==null))
                throw new InvalidDataException("标签名称、标识、参数或点位无效。");
            var o=page.Options;
            if (o[6] is not ("TCP" or "RTU") || !byte.TryParse(o[2],out var unit) ||
                !ushort.TryParse(o[3],out var start) || !ushort.TryParse(o[4],out var count) ||
                !byte.TryParse(o[11],out var area) || !Enum.TryParse<RegisterType>(o[12],out var type) ||
                page.Master && (!int.TryParse(o[5],out var period) || period is <50 or >3600000))
                throw new InvalidDataException($"请检查「{page.Label}」的站号、范围、周期和协议。");
            new RangeSpec(unit,start,count,(Area)area).Validate();
            _=new ValueFormat(type,o[13],o[14]);
            _=new PointMap().Merge(page.Points);
        }
        var roots=doc.Pages.Where(p=>p.Parent==null).ToArray();
        if (kind=="project" ? !roots.Any(p=>p.Id=="master" && p.Master) || !roots.Any(p=>p.Id=="slave" && !p.Master)
                            : roots.Length!=1)
            throw new InvalidDataException("项目缺少初始主从站，或模板包含多个根设备。");
        foreach (var task in doc.Pages.Where(p=>p.Parent!=null))
            if (!task.Master || !roots.Any(p=>p.Id==task.Parent && p.Master))
                throw new InvalidDataException($"任务「{task.Label}」的所属主站无效。");
    }

    static DocumentFile ReadDocument(string path,string kind)
    {
        using var file=File.OpenRead(path);
        if (file.Length>PointSheet.MaxBytes) throw new InvalidDataException("文件超过 32 MB。");
        var doc=JsonSerializer.Deserialize<DocumentFile>(file) ?? throw new InvalidDataException("文件为空。");
        Validate(doc,kind);
        return doc;
    }

    static void WriteDocument(string path,DocumentFile doc)
    {
        Validate(doc,doc.Kind);
        var data=JsonSerializer.SerializeToUtf8Bytes(doc);
        if (data.Length>PointSheet.MaxBytes) throw new InvalidDataException("文件超过 32 MB。");
        StudioFile.Write(path,s=>s.Write(data));
    }

    void ReportFileError(Exception ex)
    {
        Error("项目文件 · "+ex.Message);
        MessageBox.Show(this,ex.Message,"文件操作失败",MessageBoxButton.OK,MessageBoxImage.Warning);
    }

    void SaveProject(object sender,RoutedEventArgs e) => Save(false);
    void SaveProjectAs(object sender,RoutedEventArgs e) => Save(true);
    bool Save(bool saveAs)
    {
        try
        {
            string? path=projectPath;
            if (saveAs || path==null)
            {
                var dialog=new SaveFileDialog {Filter=ProjectFilter,FileName=Path.GetFileName(path) ?? "新项目",DefaultExt=".mbproj"};
                if (dialog.ShowDialog(this)!=true) return false;
                path=dialog.FileName;
            }
            if (views.Values.FirstOrDefault(v=>v.InvalidScale) is { } invalid)
                throw new InvalidDataException($"请先修正「{invalid.Label}」的倍率。");
            WriteDocument(path,new("project",1,SavePages()));
            SetProject(path);
            localWorkspace=false;
            Info($"项目已保存 · {path}");
            return true;
        }
        catch (Exception ex) { ReportFileError(ex); return false; }
    }

    bool CanLeave(bool switching)
    {
        if (!(switching && localWorkspace) && baseline==JsonSerializer.Serialize(SavePages())) return true;
        var reply=MessageBox.Show(this,"是否将当前配置保存到项目文件？选择“否”将继续且不更新项目文件。",
            ProjectLabel.Text,MessageBoxButton.YesNoCancel,MessageBoxImage.Question,MessageBoxResult.Cancel);
        return reply==MessageBoxResult.No || reply==MessageBoxResult.Yes && Save(false);
    }

    void NewProject(object sender,RoutedEventArgs e) => Switch(null,null);
    void OpenProject(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog {Filter=ProjectFilter};
        if (dialog.ShowDialog(this)!=true) return;
        try { Switch(ReadDocument(dialog.FileName,"project"),dialog.FileName); }
        catch (Exception ex) { ReportFileError(ex); }
    }

    MainWindow CreateWorkspace(DocumentFile? doc,string? path) =>
        new(storage,new Registers(),OpenSerial,new Settings(light,[],[],doc?.Pages),path);

    async void Switch(DocumentFile? doc,string? path)
    {
        if (closing || !CanLeave(true)) return;
        if (views.Values.Any(v=>v.Occupied) && MessageBox.Show(this,
            "切换项目会停止所有通信，并清空内存中的模拟值和报文。继续吗？","切换项目",
            MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        try
        {
            // 在释放现有工作台前构造并校验新工作台，不复用旧模拟数据。
            if (path!=null && string.Equals(path,projectPath,StringComparison.OrdinalIgnoreCase))
                doc=ReadDocument(path,"project");
            var next=CreateWorkspace(doc,path);
            closing=true;
            IsEnabled=false;
            await Task.WhenAll(views.Values.Where(v=>v.Source==null && v.Online).Select(v=>v.Stop()));
            next.Show();
            Application.Current.MainWindow=next;
            timer.Stop();
            closed=true;
            Close();
        }
        catch(Exception ex)
        {
            closing=false;
            IsEnabled=true;
            ReportFileError(ex);
        }
    }

    DocumentFile Device(StationView root)
    {
        if (root.InvalidScale || TasksFor(root).Any(v=>v.InvalidScale))
            throw new InvalidDataException("请先修正设备和任务的倍率。");
        var pages=SavePages().Where(p=>p.Id==root.Id || p.Parent==root.Id).ToArray();
        foreach (var page in pages) ClearEndpoint(page);
        return new("device",1,pages);
    }

    static void ClearEndpoint(Page page)
    {
        page.Options[0]="127.0.0.1";
        page.Options[7]="";
    }

    internal void ExportTemplate(StationView root)
    {
        var dialog=new SaveFileDialog {Filter=TemplateFilter,FileName="设备模板",DefaultExt=".mbdev",
            Title=$"保存 {root.Label} 和所属轮询任务（不含 IP 和串口号）"};
        if (dialog.ShowDialog(this)!=true) return;
        try
        {
            WriteDocument(dialog.FileName,Device(root));
            Info($"已保存设备模板 · {dialog.FileName}");
        }
        catch (Exception ex) { ReportFileError(ex); }
    }

    void OpenTemplate(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog {Filter=TemplateFilter};
        if (dialog.ShowDialog(this)!=true) return;
        try
        {
            var device=ReadDocument(dialog.FileName,"device");
            var root=device.Pages.Single(p=>p.Parent==null);
            if (MessageBox.Show(this,$"新增「{root.Label}」及 {device.Pages.Length-1} 个子任务，共 {device.Pages.Sum(p=>p.Points.Length)} 个自定义点。新设备保持离线。",
                "从模板新建",MessageBoxButton.OKCancel)!=MessageBoxResult.OK) return;
            AddDevice(device);
        }
        catch (Exception ex) { ReportFileError(ex); }
    }

    StationView AddDevice(DocumentFile device)
    {
        if (views.Count+device.Pages.Length>128) throw new InvalidDataException("项目最多 128 个标签。");
        StationView? root=null;
        foreach (var page in device.Pages.OrderBy(p=>p.Parent!=null))
        {
            ClearEndpoint(page);
            string name=page.Label;
            for (int i=2;views.Values.Any(v=>v.Label==name);i++)
                name=page.Label[..Math.Min(18,page.Label.Length)]+" ("+i+")";
            var view=new StationView();
            Register(view,page with {Id=Guid.NewGuid().ToString("N"),Label=name,Parent=root?.Id},root);
            Attach(view,false);
            root ??= view;
        }
        BuildNodes();
        Activate(root!.Id);
        return root;
    }
}
