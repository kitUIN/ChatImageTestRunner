using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Runner.Reporting;

namespace Runner.App;

public partial class PlanEditor : UserControl
{
    public event Action<TestPlan>? Submitted;
    public event Action<Exception>? InvalidInput;
    private readonly Dictionary<string, CheckBox> choices = new();
    private bool english;

    public PlanEditor()
    {
        InitializeComponent();
        foreach (var item in Reports.Plan("full", []).Entries)
        {
            var choice = new CheckBox { Content = item.Case, Width = 112 };
            ToolTip.SetTip(choice, item.Title);
            choice.IsCheckedChanged += InputsChanged;
            choices.Add(item.Case, choice);
            Choices.Children.Add(choice);
        }
        Mode.SelectedIndex = Selection.SelectedIndex = 0;
    }

    internal void SetLanguage(bool value)
    {
        english = value;
        var selected = Selection.SelectedIndex;
        Selection.SelectedIndex = -1;
        Selection.SelectedIndex = selected;
    }

    private string T(string zh, string en) => english ? en : zh;

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Mode is null || Selection is null || ByChanges is null) return;
        ByChanges.IsEnabled = Mode.SelectedIndex == 0;
        if (!ByChanges.IsEnabled && Selection.SelectedIndex == 2) Selection.SelectedIndex = 0;
        Cases.IsVisible = Selection.SelectedIndex == 1;
        Changes.IsVisible = Selection.SelectedIndex == 2;
        InputsChanged(sender, e);
    }

    private void InputsChanged(object? sender, RoutedEventArgs e) => PlanPreview.IsVisible = false;

    private void SelectAll(object? sender, RoutedEventArgs e)
    {
        foreach (var choice in choices.Values) choice.IsChecked = true;
    }

    private void Deselect(object? sender, RoutedEventArgs e)
    {
        foreach (var choice in choices.Values) choice.IsChecked = false;
    }

    private async void ReadGit(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not Dashboard model) return;
        LoadGit.IsEnabled = false;
        try
        {
            if (string.IsNullOrWhiteSpace(model.Project))
                throw new InvalidOperationException(T("请先在主页选择项目", "Select a project first"));
            var files = await Runner.Services.ProjectChanges.ReadAsync(model.Project, BaseRevision.Text?.Trim() ?? "", default);
            var text = string.Join(Environment.NewLine, files);
            if (text.Length > Paths.MaxLength || files.Any(f => f.IndexOfAny(['\r', '\n']) >= 0))
                throw new InvalidDataException(T("列表过大或含多行路径，请使用 CLI", "Use the CLI for a large list or multiline paths"));
            Paths.Text = text;
            ShowPlan(false);
        }
        catch (Exception ex) { InvalidInput?.Invoke(ex); }
        finally { LoadGit.IsEnabled = true; }
    }

    private async void ImportPaths(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(new()
            {
                Title = T("选择变更路径列表", "Select a change list"),
                FileTypeFilter = [FilePickerFileTypes.TextPlain, FilePickerFileTypes.All]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            if (new FileInfo(path).Length > Paths.MaxLength)
                throw new InvalidDataException(T("路径列表不能超过 1 MiB。", "The change list exceeds 1 MiB."));
            Paths.Text = await File.ReadAllTextAsync(path);
        }
        catch (Exception ex) { InvalidInput?.Invoke(ex); }
    }

    internal TestPlan ReadPlan()
    {
        string mode = Mode.SelectedIndex switch { 1 => "full", 2 => "release", _ => "fast" };
        string[] selected = Selection.SelectedIndex == 1
            ? choices.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray()
            : [];
        if (Selection.SelectedIndex == 1 && selected.Length == 0)
            throw new InvalidOperationException(T("至少选择一项测试。", "Choose one or more cases."));
        string[]? paths = Selection.SelectedIndex == 2
            ? (Paths.Text ?? "").Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : null;
        return Reports.Plan(mode, selected, paths);
    }

    private void Preview(object? sender, RoutedEventArgs e) => ShowPlan(false);
    private void Run(object? sender, RoutedEventArgs e) => ShowPlan(true);

    private void ShowPlan(bool submit)
    {
        try
        {
            var plan = ReadPlan();
            Summary.Text = $"{plan.Mode}    /    {plan.Cases.Length} {T("项用例", "cases")}    /    " +
                           $"{plan.Sessions.Count} {T("个会话", "sessions")}";
            Sessions.Text = plan.NoChanges
                ? T("变更未命中测试范围，无需启动游戏。", "No relevant changes. No game launch needed.")
                : string.Join("\n\n", plan.Sessions.Select((session, i) =>
                    $"{i + 1:D2}   {session.Layer}    {string.Join("  ·  ", session.Cases)}\n" +
                    $"{T("图形槽", "Graphics")} {session.GraphicsSlots}    {T("专服槽", "Servers")} {session.ServerSlots}" +
                    (session.Requires == null ? "" : $"    {T("依赖", "Requires")} {session.Requires}")));
            Dependencies.Text = plan.Unimplemented.Length == 0 ? "" :
                T("缺少执行驱动，将阻塞发布验收 ", "Missing drivers will block the release ") +
                string.Join(", ", plan.Unimplemented) + Environment.NewLine +
                T("当前版本不适用 ", "Not applicable to this version ") + string.Join(", ", plan.Exempt);
            PlanPreview.IsVisible = true;
            if (submit && !plan.NoChanges) Submitted?.Invoke(plan);
        }
        catch (Exception ex) { InvalidInput?.Invoke(ex); }
    }
}
