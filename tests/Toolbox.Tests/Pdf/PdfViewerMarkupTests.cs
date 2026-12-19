using System.Windows;
using PdfSharp.Pdf;
using Toolbox.App.Services;
using Toolbox.App.ViewModels.PdfViewer;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using UglyToad.PdfPig.Tokens;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.Pdf;

/// <summary>In-app viewer markups: real PDF annotations, saved to "&lt;name&gt; - Markup.pdf" via SafeFileWriter.</summary>
public class PdfViewerMarkupTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly string Root = TempDir();
        public readonly string Source;
        public readonly string Hash;
        public readonly PdfViewerServices Services;

        public Fixture(int rotate = 0)
        {
            Directory.CreateDirectory(Path.Combine(Root, "Drafting"));
            Source = Create(Path.Combine(Root, @"Drafting\0 Architecturals\PDFs\Arch Set.pdf"),
                new PageSpec(Rotate: rotate, Texts: [new("SHEET A1", 72, 72)]), new PageSpec(Texts: [new("SHEET A2", 72, 72)]));
            Hash = Sha(Source);
            Services = new PdfViewerServices(new SafeFileWriter(), new PdfMarkupWriter(), new Workspace(Path.Combine(Root, "_work")),
                new RunLog(userName: "tester"), p => new PdfFileDocument(p), Author: "Tester");
        }

        public string Target => Path.Combine(Path.GetDirectoryName(Source)!, "Arch Set - Markup.pdf");

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static UglyToad.PdfPig.PdfDocument Pig(string path) => UglyToad.PdfPig.PdfDocument.Open(path);

    private static string? Name(DictionaryToken d, string key) =>
        d.TryGet(NameToken.Create(key), out var t) && t is NameToken n ? n.Data : null;

    private static double[] Nums(DictionaryToken d, string key) =>
        d.TryGet(NameToken.Create(key), out var t) && t is ArrayToken a ? a.Data.OfType<NumericToken>().Select(n => n.Double).ToArray() : [];

    private static void AddAllKinds(PdfViewerViewModel vm)
    {
        vm.ColorHex = "#0000FF";
        vm.LineWidth = 2;
        vm.Add(vm.NewItem(MarkupKind.Ink, points: [new(100, 100), new(120, 110), new(140, 100), new(160, 130)]));
        var text = vm.NewItem(MarkupKind.Text, new Rect(100, 200, 180, 20));
        vm.AddPending(text);
        vm.CommitText(text, "Verify dimension", isNew: true);
        vm.ColorHex = "#FF0000";
        vm.Add(vm.NewItem(MarkupKind.Cloud, new Rect(300, 100, 150, 80)));
        vm.ColorHex = "#FFE600";
        vm.Add(vm.NewItem(MarkupKind.Highlight, new Rect(60, 700, 120, 14)));
        vm.ColorHex = "#FF0000";
        var callout = vm.NewItem(MarkupKind.Callout, new Rect(350, 300, 150, 30), leader: new Point(250, 400));
        vm.AddPending(callout);
        vm.CommitText(callout, "See detail 4/A5.1", isNew: true);
        vm.Add(vm.NewItem(MarkupKind.Rectangle, new Rect(100, 450, 100, 60)));
        vm.Add(vm.NewItem(MarkupKind.Arrow, points: [new(50, 600), new(150, 650)]));
        vm.Add(vm.NewItem(MarkupKind.Line, points: [new(300, 600), new(500, 600)]));
    }

    [Fact]
    public void Markup_copy_name_sits_next_to_the_source()
    {
        Assert.Equal(@"C:\p\Arch Set - Markup.pdf", PdfViewerViewModel.MarkupPathFor(@"C:\p\Arch Set.pdf"));
        Assert.Equal(@"C:\p\Arch Set - Markup.pdf", PdfViewerViewModel.MarkupPathFor(@"C:\p\Arch Set - Markup.pdf"));
        Assert.True(PdfViewerViewModel.IsMarkupCopy(@"C:\p\x - markup.pdf"));
    }

    [Fact]
    public async Task Save_writes_real_annotations_to_a_markup_copy_and_never_touches_the_original()
    {
        using var f = new Fixture();
        using var vm = new PdfViewerViewModel(f.Services);
        await vm.OpenAsync(f.Source);
        Assert.Null(vm.Error);
        Assert.Equal(2, vm.PageCount);
        Assert.Equal(f.Target, vm.SaveTarget);
        await vm.RenderAsync(400);
        Assert.NotNull(vm.PageImage);

        AddAllKinds(vm);
        Assert.Equal(8, vm.Items.Count);
        var result = await vm.SaveAsync();

        Assert.NotNull(result);
        Assert.Null(vm.Error);
        Assert.Equal(f.Target, result!.TargetPath);
        Assert.Null(result.ArchivedTo);
        Assert.Equal(f.Hash, Sha(f.Source)); // original unchanged
        Assert.Empty(vm.Items);                // markups are now in the PDF
        Assert.Equal(f.Target, vm.OpenedPath);
        Assert.Equal(8, vm.ExistingCount);
        Assert.False(vm.IsDirty);

        using var doc = Pig(f.Target);
        var annots = doc.GetPage(1).GetAnnotations().ToList();
        Assert.Equal(["Ink", "FreeText", "Polygon", "Highlight", "FreeText", "Square", "Line", "Line"],
            annots.Select(a => Name(a.AnnotationDictionary, "Subtype")));
        Assert.Empty(doc.GetPage(2).GetAnnotations());

        // Colours and rectangles (user space: y up from the bottom of a 792 pt page).
        Assert.Equal([0.0, 0, 1], Nums(annots[0].AnnotationDictionary, "C"));
        Assert.Equal([1.0, 0, 0], Nums(annots[2].AnnotationDictionary, "C"));
        var sq = annots[5].Rectangle;
        // The rectangle's /Rect is its box grown by half the line width (2 pt).
        Assert.Equal(99, sq.Left, 3);
        Assert.Equal(792 - 511, sq.Bottom, 3);
        Assert.Equal(201, sq.Right, 3);
        Assert.Equal(792 - 449, sq.Top, 3);
        Assert.Equal("Tester", annots[5].AnnotationDictionary.TryGet(NameToken.Create("T"), out var t) ? ((StringToken)t).Data : null);

        // Pen: one InkList stroke in user space, width 2.
        var ink = annots[0].AnnotationDictionary;
        Assert.True(ink.TryGet(NameToken.Create("InkList"), out var il));
        var stroke = ((ArrayToken)((ArrayToken)il).Data[0]).Data.OfType<NumericToken>().Select(n => n.Double).ToArray();
        Assert.Equal([100.0, 692, 120, 682, 140, 692, 160, 662], stroke);
        Assert.True(ink.TryGet(NameToken.Create("BS"), out var bs));
        Assert.True(((DictionaryToken)bs).TryGet(NameToken.Create("W"), out var w));
        Assert.Equal(2, ((NumericToken)w).Double);

        // Cloud: Bluebeam polygon cloud with the cloudy border effect.
        var cloud = annots[2].AnnotationDictionary;
        Assert.Equal("PolygonCloud", Name(cloud, "IT"));
        Assert.True(cloud.TryGet(NameToken.Create("BE"), out var be));
        Assert.Equal("C", Name((DictionaryToken)be, "S"));
        Assert.Equal([300.0, 692, 450, 692, 450, 612, 300, 612], Nums(cloud, "Vertices"));

        // Callout: FreeTextCallout with a 3-point /CL leader that ends at the tip.
        var co = annots[4].AnnotationDictionary;
        Assert.Equal("FreeTextCallout", Name(co, "IT"));
        var cl = Nums(co, "CL");
        Assert.Equal(6, cl.Length);
        Assert.Equal(250, cl[0], 3);
        Assert.Equal(792 - 400, cl[1], 3);
        Assert.Equal("See detail 4/A5.1", annots[4].Content);
        Assert.Equal("Verify dimension", annots[1].Content);

        // Arrow and plain line.
        Assert.Equal("LineArrow", Name(annots[6].AnnotationDictionary, "IT"));
        Assert.Null(Name(annots[7].AnnotationDictionary, "IT"));
        Assert.Equal([300.0, 192, 500, 192], Nums(annots[7].AnnotationDictionary, "L"));

        // Highlight keeps its colour and quad points.
        Assert.Equal(8, Nums(annots[3].AnnotationDictionary, "QuadPoints").Length);

        // The save is logged as a run with one output, so the Project files pane lists it.
        var index = ProjectFileScanner.Build(new ProjectContext(f.Root));
        var group = Assert.Single(index.Outputs);
        Assert.Equal(ProjectFilesService.MarkupToolId, group.ToolId);
        Assert.Equal(f.Target, Assert.Single(group.Files).Path);
        Assert.Contains(index.Linked, l => l.Path == f.Source && l.Role == "Markup source");
    }

    [Fact]
    public async Task Reopening_shows_the_markup_copy_and_a_second_save_archives_the_first()
    {
        using var f = new Fixture();
        using (var vm = new PdfViewerViewModel(f.Services))
        {
            await vm.OpenAsync(f.Source);
            vm.Add(vm.NewItem(MarkupKind.Rectangle, new Rect(100, 100, 50, 50)));
            await vm.SaveAsync();
        }

        using var again = new PdfViewerViewModel(f.Services);
        await again.OpenAsync(f.Source);
        Assert.Equal(f.Target, again.OpenedPath);
        Assert.Contains("markup copy", again.Notice);
        Assert.Equal(1, again.ExistingCount); // earlier markups show read-only
        again.Add(again.NewItem(MarkupKind.Cloud, new Rect(200, 200, 80, 60)));
        var result = await again.SaveAsync();

        Assert.NotNull(result!.ArchivedTo);
        Assert.True(File.Exists(result.ArchivedTo));
        Assert.Equal(f.Target, result.TargetPath);
        Assert.Equal(f.Hash, Sha(f.Source));
        using (var archived = Pig(result.ArchivedTo!)) Assert.Single(archived.GetPage(1).GetAnnotations());
        using (var now = Pig(f.Target)) Assert.Equal(["Square", "Polygon"],
            now.GetPage(1).GetAnnotations().Select(a => Name(a.AnnotationDictionary, "Subtype")));
        var file = Assert.Single(Assert.Single(ProjectFileScanner.Build(new ProjectContext(f.Root)).Outputs).Files);
        Assert.Single(file.Archived);
    }

    [Fact]
    public async Task Undo_move_delete_and_text_commit()
    {
        using var f = new Fixture();
        using var vm = new PdfViewerViewModel(f.Services);
        await vm.OpenAsync(f.Source);
        Assert.False(vm.SaveCommand.CanExecute(null));

        var r = vm.NewItem(MarkupKind.Rectangle, new Rect(10, 10, 40, 20));
        vm.Add(r);
        Assert.True(vm.IsDirty);
        Assert.Same(r, vm.HitTest(new Point(30, 20), 2));
        vm.Selected = r;
        vm.Move(r, 100, 50);
        var moved = Assert.Single(vm.Items);
        Assert.Equal(new Rect(110, 60, 40, 20), moved.Box);
        Assert.Same(moved, vm.Selected);
        vm.ColorHex = "#008000"; // recolours the selection
        Assert.Equal("#008000", vm.Items[0].ColorHex);
        vm.UndoCommand.Execute(null);
        Assert.Equal("#FF0000", vm.Items[0].ColorHex);
        vm.UndoCommand.Execute(null);
        Assert.Equal(new Rect(10, 10, 40, 20), vm.Items[0].Box);

        vm.Selected = vm.Items[0];
        vm.DeleteCommand.Execute(null);
        Assert.Empty(vm.Items);
        vm.UndoCommand.Execute(null);
        Assert.Single(vm.Items);
        vm.UndoCommand.Execute(null);
        Assert.Empty(vm.Items);
        Assert.False(vm.IsDirty);

        // Empty text removes a new text markup without an undo step.
        var t = vm.NewItem(MarkupKind.Text, new Rect(0, 0, 100, 20));
        vm.AddPending(t);
        Assert.Null(vm.CommitText(t, "   ", isNew: true));
        Assert.Empty(vm.Items);
        Assert.False(vm.UndoCommand.CanExecute(null));

        // Markups stay on their page.
        vm.Add(vm.NewItem(MarkupKind.Line, points: [new(0, 0), new(50, 50)]));
        await vm.GoToPageAsync(1);
        Assert.Empty(vm.PageItems);
        Assert.Null(vm.HitTest(new Point(25, 25), 3));
    }

    [Fact]
    public async Task Existing_annotations_are_read_in_the_displayed_frame()
    {
        using var f = new Fixture(rotate: 90);
        var marked = Path.Combine(f.Root, "marked.pdf");
        await new PdfMarkupWriter().WriteAsync(f.Source, marked, [new Markup(MarkupKind.Rectangle, 0, new RectPt(100, 50, 200, 80), ColorHex: "#0000FF", LineWidth: 1)]);

        var a = Assert.Single(PdfAnnotationReader.Read(marked));
        Assert.Equal("Square", a.Subtype);
        Assert.Equal("#0000FF", a.ColorHex);
        // The box grown by half the 1 pt line width.
        Assert.Equal(99.5, a.Box.X, 3);
        Assert.Equal(49.5, a.Box.Y, 3);
        Assert.Equal(201, a.Box.W, 3);
        Assert.Equal(81, a.Box.H, 3);
    }

    [Fact]
    public async Task Cloud_and_line_width_follow_the_markup()
    {
        var dir = TempDir();
        var src = Create(Path.Combine(dir, "src.pdf"), new PageSpec());
        var outp = Path.Combine(dir, "out.pdf");
        await new PdfMarkupWriter().WriteAsync(src, outp,
        [
            new Markup(MarkupKind.Cloud, 0, new RectPt(100, 100, 100, 100), LineWidth: 3),
            new Markup(MarkupKind.Ink, 0, default, Vertices: [(10, 10), (20, 20)], LineWidth: 0),
        ]);
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(outp, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        var annots = doc.Pages[0].Elements.GetArray("/Annots")!.Elements.Select(e => (PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)e).Value).ToList();
        Assert.Equal(3, annots[0].Elements.GetDictionary("/BS")!.Elements.GetReal("/W"));
        Assert.Equal(1.5, annots[1].Elements.GetDictionary("/BS")!.Elements.GetReal("/W"));
        Assert.Equal("/Ink", annots[1].Elements.GetName("/Subtype"));
        await Assert.ThrowsAsync<ArgumentException>(() => new PdfMarkupWriter().WriteAsync(src, Path.Combine(dir, "bad.pdf"),
            [new Markup(MarkupKind.Ink, 0, default, Vertices: [(1, 1)])]));
    }
}
