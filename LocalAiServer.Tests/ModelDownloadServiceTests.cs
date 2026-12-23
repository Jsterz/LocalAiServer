using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Tests for the per-engine downloadable model catalog, the PC-spec "Recommended"
/// heuristic, and the download/acquire service (atomic file writes, cancellation,
/// HTTPS-only, existing-file skip). No test touches the network: requests run
/// through a fake handler.
/// </summary>
public sealed class ModelDownloadServiceTests
{
    // ---------------------------------------------------------------------
    // Catalog
    // ---------------------------------------------------------------------

    [Fact]
    public void Catalog_BasaltModels_AreHttpsBasaltFiles()
    {
        var models = ModelCatalog.GetModels(EngineKind.Basalt);

        Assert.NotEmpty(models);
        Assert.Equal(models.Count, models.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var model in models)
        {
            Assert.Equal(EngineKind.Basalt, model.Engine);
            Assert.True(model.SizeBytes > 0);
            Assert.NotEmpty(model.Files);
            foreach (var file in model.Files)
            {
                Assert.EndsWith(".basalt", file.FileName, StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith("https://", file.Url, StringComparison.Ordinal);
                Assert.True(file.SizeBytes > 0);
            }
        }
        Assert.Contains(models, m => m.Name.Contains("Qwen4", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Catalog_BasaltModels_HaveUniqueNamesAndFiles()
    {
        var models = ModelCatalog.GetModels(EngineKind.Basalt);

        Assert.Equal(models.Count, models.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(models.Count, models.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var files = models.SelectMany(m => m.Files).Select(f => f.FileName).ToList();
        Assert.Equal(files.Count, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(models, m => m.Name == "Qwen3.8 27B (NVFP4)");
        Assert.Contains(models, m => m.Name == "Qwen3.6 35B-A3B (NVFP4)");
    }

    [Fact]
    public void Catalog_LlamaCppModels_HaveUniqueNamesAndExpandedFamilies()
    {
        var models = ModelCatalog.GetModels(EngineKind.LlamaCpp);

        Assert.True(models.Count >= 20, $"Expected an expanded llama.cpp catalog, got {models.Count} models.");
        Assert.Equal(models.Count, models.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(models.Count, models.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var files = models.SelectMany(m => m.Files).Select(f => f.FileName).ToList();
        Assert.Equal(files.Count, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var names = models.Select(m => m.Name).ToList();
        Assert.Contains("LFM3 1.7B (Q4_K_M)", names);
        Assert.Contains("Qwen3.5 9B (Q4_K_M)", names);
        Assert.Contains("Gemma 4 E4B (Q4_K_M)", names);
        Assert.Contains("Gemma 4 26B-A4B (UD-Q4_K_M)", names);
        Assert.Contains("Qwen3.8 27B (UD-Q4_K_M)", names);
        Assert.Contains("Muse Glimmer 1.5 30B (UD-Q4_K_XL)", names);
        Assert.Contains("Inkling 2 Mini (UD-Q4_K_M)", names);
        Assert.Contains("Nemotron 3.5 Lightning 30B-A3B (UD-Q4_K_M)", names);
        Assert.Contains("Qwen4 35B-A3B (UD-Q4_K_M)", names);
    }

    [Fact]
    public void CompatibleModels_RemovesModelsThatDoNotFitThisPc()
    {
        // 32 GB RAM + 8 GB VRAM: budget = 20.4 GiB. 23.5 GiB Nemotron and 32.8 GiB Qwen4 are removed.
        var budget = ModelCatalog.BudgetGb(32, 8);
        var compatible = ModelCatalog.GetCompatibleModels(EngineKind.LlamaCpp, 32, 8);

        Assert.NotEmpty(compatible);
        Assert.All(compatible, model => Assert.True(model.SizeGb <= budget, $"{model.Name} exceeds the budget."));
        var names = compatible.Select(m => m.Name).ToList();
        Assert.Contains("Gemma 4 26B-A4B (UD-Q4_K_M)", names);
        Assert.DoesNotContain("Nemotron 3.5 Lightning 30B-A3B (UD-Q4_K_M)", names);
        Assert.DoesNotContain("Qwen4 35B-A3B (UD-Q4_K_M)", names);
        Assert.Equal(compatible.OrderBy(m => m.SizeBytes).Select(m => m.Id), compatible.Select(m => m.Id));

        // A workstation budget gets the larger models too.
        var workstation = ModelCatalog.GetCompatibleModels(EngineKind.LlamaCpp, 128, 64).Select(m => m.Name).ToList();
        Assert.Contains("Nemotron 3.5 Lightning 30B-A3B (UD-Q4_K_M)", workstation);
        Assert.Contains("Qwen4 35B-A3B (UD-Q4_K_M)", workstation);

        // Nothing fits a 2 GB / no-GPU PC: only the smallest model is offered.
        var tiny = ModelCatalog.GetCompatibleModels(EngineKind.LlamaCpp, 2, 0);
        Assert.Equal("Qwen2.5 1.5B Instruct (Q4_K_M)", Assert.Single(tiny).Name);
    }

    [Fact]
    public void CompatibleModels_Basalt_FiltersOutTooLargeModels()
    {
        var budget = ModelCatalog.BudgetGb(32, 8);
        var compatible = ModelCatalog.GetCompatibleModels(EngineKind.Basalt, 32, 8);

        Assert.All(compatible, model => Assert.True(model.SizeGb <= budget, $"{model.Name} exceeds the budget."));
        var names = compatible.Select(m => m.Name).ToList();
        Assert.Contains("Gemma 4 26B-A4B (NVFP4 F8)", names);
        Assert.Contains("Inkling 2 Mini (NVFP4)", names);
        // Dense packs cannot spill weights to system RAM; they need enough VRAM.
        Assert.DoesNotContain("Qwen3.8 27B (NVFP4)", names);
        Assert.DoesNotContain("Muse Glimmer 1.5 30B (NVFP4)", names);
        Assert.DoesNotContain("Gemma 4 31B (NVFP4 F8)", names);
        Assert.DoesNotContain("Qwen4 35B-A3B (NVFP4)", names);
        Assert.DoesNotContain("Qwen4 35B-A3B (MXFP8)", names);

        // A workstation's VRAM fits the larger dense packs too.
        var workstation = ModelCatalog.GetCompatibleModels(EngineKind.Basalt, 128, 64).Select(m => m.Name).ToList();
        Assert.Contains("Qwen3.8 27B (NVFP4)", workstation);
        Assert.Contains("Muse Glimmer 1.5 30B (NVFP4)", workstation);
        Assert.Contains("Gemma 4 31B (NVFP4 F8)", workstation);
    }

    [Fact]
    public void CompatibleModels_Basalt_DenseMuseNotOfferedOn16GbCard_AndLaunchIsBlocked()
    {
        // 32 GB RAM + 16 GB VRAM: MoE packs can spill experts to RAM, so the
        // 32 GB Qwen4 reference model fits (and wins), while dense packs that
        // exceed the card's VRAM (Muse 18 GB, Gemma 4 31B 24.3 GB) do not.
        var compatible = ModelCatalog.GetCompatibleModels(EngineKind.Basalt, 32, 16);
        var names = compatible.Select(m => m.Name).ToList();

        Assert.Contains("Gemma 4 12B (F8)", names);
        Assert.Contains("Gemma 4 26B-A4B (NVFP4 F8)", names);
        Assert.Contains("Inkling 2 Mini (NVFP4)", names);
        Assert.Contains("Muse Glimmer 1.5 30B (STQ 2.50bpw)", names);
        Assert.Contains("Qwen4 35B-A3B (NVFP4)", names);
        Assert.DoesNotContain("Muse Glimmer 1.5 30B (NVFP4)", names);
        Assert.DoesNotContain("Gemma 4 31B (NVFP4 F8)", names);
        Assert.DoesNotContain("Qwen3.8 27B (NVFP4)", names);
        Assert.DoesNotContain("Qwen3.6 35B-A3B (NVFP4)", names);
        Assert.DoesNotContain("Mistral 5 Nano (MXFP4)", names);

        var stq = ModelCatalog.FindCatalogModel(
            EngineKind.Basalt, @"C:\Models\Muse-Glimmer-1.5-30B-STQ-2.50bpw-Attn3.00.basalt");
        Assert.NotNull(stq);
        Assert.Equal("STQ 2.50bpw", stq!.Quant);
        Assert.Equal(13305826627, stq.SizeBytes);
        Assert.False(stq.CanOffloadToRam);
        Assert.Contains("florian862-art/Muse-Glimmer-1.5-30B-STQ-Basalt", stq.Files[0].Url);
        Assert.Null(ModelCatalog.LaunchBlockedReason(
            EngineKind.Basalt, @"C:\Models\Muse-Glimmer-1.5-30B-STQ-2.50bpw-Attn3.00.basalt", vramGb: 16));

        var rec = ModelCatalog.Recommend(EngineKind.Basalt, 32, 16);
        Assert.NotNull(rec);
        Assert.Equal("Qwen4 35B-A3B (NVFP4)", rec!.Model.Name);
        Assert.True(rec.FitsComfortably);

        var muse = ModelCatalog.FindCatalogModel(EngineKind.Basalt, @"C:\Models\Muse-Glimmer-1.5-30B-NVFP4.basalt");
        Assert.NotNull(muse);
        Assert.False(muse!.CanOffloadToRam);
        Assert.True(muse.RequiresVram);

        // The dense model is explained instead of launching an engine that exits.
        var blocked = ModelCatalog.LaunchBlockedReason(
            EngineKind.Basalt, @"C:\Models\Muse-Glimmer-1.5-30B-NVFP4.basalt", vramGb: 16);
        Assert.NotNull(blocked);
        Assert.Contains("dense", blocked!, StringComparison.OrdinalIgnoreCase);

        // Qwen4 is an MoE pack that works on this PC; never block it on size alone.
        Assert.Null(ModelCatalog.LaunchBlockedReason(
            EngineKind.Basalt, @"C:\Models\Qwen4-35B-A3B-NVFP4.basalt", vramGb: 16));
        // A dense pack that does fit the card is allowed.
        Assert.Null(ModelCatalog.LaunchBlockedReason(
            EngineKind.Basalt, @"C:\Models\Gemma-4-12B-it-F8.basalt", vramGb: 16));
    }

    [Fact]
    public void BuildDownloadList_RecommendedModelAlreadyInstalled_HasBothRecommendedAndInstalledFlags()
    {
        using var dir = new TestDirectory();
        var name = "Qwen4-35B-A3B-NVFP4.basalt";
        var path = Path.Combine(dir.Path, name);
        File.WriteAllBytes(path, new byte[128]);

        var items = ModelCatalog.BuildDownloadList(
            EngineKind.Basalt, 32, 16, dir.Path,
            fileLengthProvider: key => key == name && File.Exists(path)
                ? ModelCatalog.FindCatalogFileSize(EngineKind.Basalt, name)
                : new FileInfo(path).Length);

        var row = Assert.Single(items, item => item.Model.Name == "Qwen4 35B-A3B (NVFP4)");
        Assert.True(row.IsRecommended);
        Assert.True(row.IsInstalled);
        Assert.False(row.IsInstalledOnly);
        Assert.Single(items, item => item.IsRecommended);
    }

    [Fact]
    public void Catalog_LlamaCppModels_AreHttpsGgufFiles()
    {
        var models = ModelCatalog.GetModels(EngineKind.LlamaCpp);

        Assert.NotEmpty(models);
        foreach (var model in models)
        {
            Assert.Equal(EngineKind.LlamaCpp, model.Engine);
            Assert.True(model.SizeGb > 0);
            Assert.NotEmpty(model.Files);
            Assert.All(model.Files, file =>
            {
                Assert.EndsWith(".gguf", file.FileName, StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith("https://", file.Url, StringComparison.Ordinal);
            });
        }
    }

    [Fact]
    public void Catalog_EnginesOfferDifferentModels()
    {
        var basalt = ModelCatalog.GetModels(EngineKind.Basalt).Select(m => m.Id).ToHashSet();
        var llama = ModelCatalog.GetModels(EngineKind.LlamaCpp).Select(m => m.Id).ToHashSet();
        Assert.Empty(basalt.Intersect(llama));
    }

    // ---------------------------------------------------------------------
    // Recommendation
    // ---------------------------------------------------------------------

    [Fact]
    public void Recommend_PicksLargestModelThatFitsBudget()
    {
        // (8 + 16) * 0.85 = 20.4 GiB budget: Gemma 4 26B-A4B (~15.8 GiB) is the largest fit.
        var rec = ModelCatalog.Recommend(EngineKind.LlamaCpp, ramGb: 32, vramGb: 8);

        Assert.NotNull(rec);
        Assert.True(rec!.FitsComfortably);
        Assert.Equal("Gemma 4 26B-A4B (UD-Q4_K_M)", rec.Model.Name);
        Assert.Equal(15.8, rec.Model.SizeGb, precision: 1);
        Assert.InRange(rec.BudgetGb, 20.0, 20.8);
    }

    [Fact]
    public void Recommend_SmallPc_PicksModelWithinHalfRamBudget()
    {
        // (0 + 4) * 0.85 = 3.4 GiB budget: Gemma 4 E2B (~2.9 GiB) is the largest fit.
        var rec = ModelCatalog.Recommend(EngineKind.LlamaCpp, ramGb: 8, vramGb: 0);

        Assert.NotNull(rec);
        Assert.True(rec!.FitsComfortably);
        Assert.Equal("Gemma 4 E2B (Q4_K_M)", rec.Model.Name);
    }

    [Fact]
    public void Recommend_HighEndPc_PicksLargestBasaltModel()
    {
        // (64 + 64) * 0.85 = 108.8 GiB budget: Qwen4 35B-A3B MXFP8 (~57.6 GiB) wins.
        var rec = ModelCatalog.Recommend(EngineKind.Basalt, ramGb: 128, vramGb: 64);

        Assert.NotNull(rec);
        Assert.True(rec!.FitsComfortably);
        Assert.Contains("MXFP8", rec.Model.Name);
    }

    [Fact]
    public void Recommend_WhenNothingFits_FallsBackToSmallest()
    {
        var rec = ModelCatalog.Recommend(EngineKind.LlamaCpp, ramGb: 2, vramGb: 0);

        Assert.NotNull(rec);
        Assert.False(rec!.FitsComfortably);
        Assert.Equal("Qwen2.5 1.5B Instruct (Q4_K_M)", rec.Model.Name);
    }

    [Fact]
    public void Recommend_UnknownSpecs_ReturnsSmallestNotComfortable()
    {
        var rec = ModelCatalog.Recommend(EngineKind.LlamaCpp, ramGb: 0, vramGb: 0);

        Assert.NotNull(rec);
        Assert.False(rec!.FitsComfortably);
        Assert.Equal("Qwen2.5 1.5B Instruct (Q4_K_M)", rec.Model.Name);
    }

    [Theory]
    [InlineData(32, 8, "32 GB RAM, 8 GB VRAM")]
    [InlineData(16, 0, "16 GB RAM, no GPU detected")]
    [InlineData(0, 0, "RAM unknown, no GPU detected")]
    public void DescribePc_FormatsBasis(double ram, double vram, string expected)
    {
        Assert.Equal(expected, ModelCatalog.DescribePc(ram, vram, hasGpu: false));
    }

    [Fact]
    public void DescribePc_IntegratedGpu()
    {
        Assert.Equal("16 GB RAM, integrated GPU (shared RAM)", ModelCatalog.DescribePc(16, 0, hasGpu: true));
    }

    // ---------------------------------------------------------------------
    // File downloads
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Download_FileModel_WritesFileAtomically_AndReportsProgress()
    {
        using var dir = new TestDirectory();
        var payload = Enumerable.Range(0, 2048).Select(i => (byte)(i % 251)).ToArray();
        var requests = 0;
        var handler = new FakeHandler(_ =>
        {
            requests++;
            return Respond(new ByteArrayContent(payload));
        });
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, "test.gguf", payload.Length,
            new ModelFile("https://example.test/test.gguf", "test.gguf", payload.Length));
        var updates = new List<ModelDownloadProgress>();

        var paths = await service.DownloadAsync(
            model, dir.Path, progress: new SyncProgress<ModelDownloadProgress>(updates.Add));

        var saved = Assert.Single(paths);
        Assert.Equal(Path.Combine(dir.Path, "test.gguf"), saved);
        Assert.Equal(payload, await File.ReadAllBytesAsync(saved));
        Assert.Single(Directory.GetFiles(dir.Path)); // no temp file left behind
        Assert.Equal(1, requests);
        Assert.Contains(updates, u => u.Percent == 100);
        Assert.Contains(updates, u => u.Message.Contains("test.gguf", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Download_MultiFileModel_DownloadsEveryFile()
    {
        using var dir = new TestDirectory();
        var handler = new FakeHandler(req => Respond(new ByteArrayContent(
            req.RequestUri!.AbsolutePath.Contains("part1") ? new byte[] { 1, 2 } : new byte[] { 3, 4, 5 })));
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.Basalt, "p1.basalt", 5,
            new ModelFile("https://example.test/part1.basalt", "model-01.basalt", 2),
            new ModelFile("https://example.test/part2.basalt", "model-02.basalt", 3));

        var paths = await service.DownloadAsync(model, dir.Path);

        Assert.Equal(2, paths.Count);
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(Path.Combine(dir.Path, "model-01.basalt")));
        Assert.Equal(new byte[] { 3, 4, 5 }, await File.ReadAllBytesAsync(Path.Combine(dir.Path, "model-02.basalt")));
    }

    [Fact]
    public async Task Download_ExistingDestination_IsKeptAndHttpSkipped()
    {
        using var dir = new TestDirectory();
        var destination = Path.Combine(dir.Path, "existing.gguf");
        var existingContent = "already here";
        await File.WriteAllTextAsync(destination, existingContent);
        var requests = 0;
        var handler = new FakeHandler(_ =>
        {
            requests++;
            return Respond(new ByteArrayContent(new byte[] { 9 }));
        });
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, "existing.gguf", existingContent.Length,
            new ModelFile("https://example.test/existing.gguf", "existing.gguf", existingContent.Length));
        var updates = new List<ModelDownloadProgress>();

        var paths = await service.DownloadAsync(
            model, dir.Path, progress: new SyncProgress<ModelDownloadProgress>(updates.Add));

        Assert.Equal(destination, Assert.Single(paths));
        Assert.Equal(existingContent, await File.ReadAllTextAsync(destination));
        Assert.Equal(0, requests);
        Assert.Contains(updates, u => u.Percent == 100 && u.Message.Contains("already", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Download_IncompleteExistingDestination_IsRemovedAndDownloadedAgain()
    {
        using var dir = new TestDirectory();
        var destination = Path.Combine(dir.Path, "partial.gguf");
        await File.WriteAllBytesAsync(destination, [1, 2, 3]); // half-downloaded file
        var payload = Enumerable.Range(0, 10).Select(i => (byte)i).ToArray();
        var handler = new FakeHandler(_ => Respond(new ByteArrayContent(payload)));
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, "partial.gguf", payload.Length,
            new ModelFile("https://example.test/partial.gguf", "partial.gguf", payload.Length));
        var updates = new List<ModelDownloadProgress>();

        var paths = await service.DownloadAsync(
            model, dir.Path, progress: new SyncProgress<ModelDownloadProgress>(updates.Add));

        Assert.Equal(destination, Assert.Single(paths));
        Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
        Assert.Contains(updates, u => u.Message.Contains("incomplete", StringComparison.OrdinalIgnoreCase));
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task Download_TruncatedResponse_IsRejectedAndPartialFileRemoved()
    {
        using var dir = new TestDirectory();
        var handler = new FakeHandler(_ => Respond(new FakeContent(
            declaredLength: 10,
            streamFactory: () => new MemoryStream(new byte[] { 1, 2, 3, 4 }))));
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, "truncated.gguf", 10,
            new ModelFile("https://example.test/truncated.gguf", "truncated.gguf", 10));

        await Assert.ThrowsAsync<IOException>(() => service.DownloadAsync(model, dir.Path));

        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task Download_RemovesStaleTempFilesBeforeStarting()
    {
        using var dir = new TestDirectory();
        var stale = Path.Combine(dir.Path, ".download-stale123");
        await File.WriteAllTextAsync(stale, "leftover");
        var payload = new byte[] { 4, 5, 6 };
        var handler = new FakeHandler(_ => Respond(new ByteArrayContent(payload)));
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, "fresh.gguf", payload.Length,
            new ModelFile("https://example.test/fresh.gguf", "fresh.gguf", payload.Length));

        var paths = await service.DownloadAsync(model, dir.Path);

        Assert.Equal(Path.Combine(dir.Path, "fresh.gguf"), Assert.Single(paths));
        Assert.False(File.Exists(stale));
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task Download_NonHttpsUrl_IsRejectedBeforeAnyRequest()
    {
        using var dir = new TestDirectory();
        var requests = 0;
        var handler = new FakeHandler(_ =>
        {
            requests++;
            return Respond(new ByteArrayContent(new byte[] { 1 }));
        });
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, "bad.gguf", 1,
            new ModelFile("http://example.test/bad.gguf", "bad.gguf", 1));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadAsync(model, dir.Path));

        Assert.Contains("HTTPS", ex.Message);
        Assert.Equal(0, requests);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Theory]
    [InlineData("../evil.gguf")]
    [InlineData("sub/evil.gguf")]
    public async Task Download_InvalidFileName_IsRejected(string fileName)
    {
        using var dir = new TestDirectory();
        using var client = new HttpClient(new FakeHandler(_ => Respond(new ByteArrayContent([1]))));
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, fileName, 1,
            new ModelFile("https://example.test/evil.gguf", fileName, 1));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadAsync(model, dir.Path));

        Assert.Contains("file name", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task Download_CancelledMidStream_DeletesPartialFile()
    {
        using var dir = new TestDirectory();
        using var cts = new CancellationTokenSource();
        var handler = new FakeHandler(_ => Respond(new FakeContent(
            declaredLength: 81920 * 10,
            streamFactory: () => new ChunkThenWaitStream(81920))));
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, "big.gguf", 81920,
            new ModelFile("https://example.test/big.gguf", "big.gguf", 81920));
        var updates = new List<ModelDownloadProgress>();
        var progress = new SyncProgress<ModelDownloadProgress>(p =>
        {
            updates.Add(p);
            if (p.Percent is > 0 and < 100) cts.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.DownloadAsync(model, dir.Path, progress: progress, ct: cts.Token));

        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
        Assert.Contains(updates, u => u.Percent is > 0 and < 100);
    }

    [Fact]
    public async Task Download_DeclaredLengthAboveCap_IsRejectedBeforeReading()
    {
        using var dir = new TestDirectory();
        var streamCreated = false;
        var handler = new FakeHandler(_ => Respond(new FakeContent(
            declaredLength: ModelDownloadService.MaxModelFileBytes + 1,
            streamFactory: () =>
            {
                streamCreated = true;
                return new MemoryStream(new byte[16]);
            })));
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);
        var model = TestModel(EngineKind.LlamaCpp, "huge.gguf", 16,
            new ModelFile("https://example.test/huge.gguf", "huge.gguf", 16));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadAsync(model, dir.Path));

        Assert.Contains("too large", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(streamCreated);
        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }

    // ---------------------------------------------------------------------
    // Convenience recommendation download
    // ---------------------------------------------------------------------

    [Fact]
    public async Task DownloadRecommendedAsync_DownloadsSmallestFitForLowMemoryPc()
    {
        using var dir = new TestDirectory();
        var payload = new byte[] { 1, 2, 3 };
        var requested = new List<Uri>();
        var handler = new FakeHandler(request =>
        {
            requested.Add(request.RequestUri!);
            return Respond(new ByteArrayContent(payload));
        });
        using var client = new HttpClient(handler);
        var service = new ModelDownloadService(client);

        // 2 GB RAM / no GPU: budget 0.85 GiB -> nothing fits -> smallest (Qwen2.5 1.5B).
        var paths = await service.DownloadRecommendedAsync(
            EngineKind.LlamaCpp, ramGb: 2, vramGb: 0, dir.Path);

        var saved = Assert.Single(paths);
        Assert.Equal(Path.Combine(dir.Path, "Qwen2.5-1.5B-Instruct-Q4_K_M.gguf"), saved);
        Assert.True(File.Exists(saved));
        var uri = Assert.Single(requested);
        Assert.Contains("Qwen2.5-1.5B-Instruct-Q4_K_M.gguf", uri.AbsoluteUri);
    }

    // ---------------------------------------------------------------------
    // Download list (compatible catalog + installed models, no duplicates)
    // ---------------------------------------------------------------------

    [Fact]
    public void BuildDownloadList_HidesInstalledIncompatibleCatalogModel_AndShowsCompatibleCompressedModel()
    {
        using var dir = new TestDirectory();
        var oldMuse = "Muse-Glimmer-1.5-30B-NVFP4.basalt";
        var stqMuse = "Muse-Glimmer-1.5-30B-STQ-2.50bpw-Attn3.00.basalt";
        var oldMusePath = Path.Combine(dir.Path, oldMuse);
        File.WriteAllBytes(oldMusePath, new byte[128]);

        var items = ModelCatalog.BuildDownloadList(
            EngineKind.Basalt, 32, 16, dir.Path,
            fileLengthProvider: name => name == oldMuse && File.Exists(oldMusePath)
                ? ModelCatalog.FindCatalogFileSize(EngineKind.Basalt, oldMuse)
                : 128);

        // The uncompressed Muse NVFP4 pack exceeds this card's VRAM and must not
        // appear in the download list even when its file is already in Models.
        Assert.DoesNotContain(items, item =>
            item.Model.Name == "Muse Glimmer 1.5 30B (NVFP4)" ||
            Path.GetFileName(item.Model.Name) == oldMuse);

        // The compressed STQ pack fits 16 GB VRAM and is offered for download.
        var stq = Assert.Single(items, item => item.Model.Name == "Muse Glimmer 1.5 30B (STQ 2.50bpw)");
        Assert.False(stq.IsInstalled);
        Assert.Equal(stqMuse, Path.GetFileName(stq.Model.Files[0].FileName));

        // Every catalog row in the list fits this hardware and exactly one is recommended.
        Assert.All(items.Where(i => !i.Model.Id.StartsWith("installed:", StringComparison.Ordinal)),
            item => Assert.True(ModelCatalog.FitsMemory(item.Model, 32, 16)));
        Assert.Single(items, item => item.IsRecommended);
    }

    [Fact]
    public void BuildDownloadList_MarksRecommendedAndInstalled_WithoutDuplicates()
    {
        using var dir = new TestDirectory();
        var fakeGguf = MakeFakeGguf(64);
        // A half-downloaded catalog model file: must NOT show as installed yet.
        File.WriteAllBytes(Path.Combine(dir.Path, "gemma-4-E4B-it-Q4_K_M.gguf"), fakeGguf);
        // Its paired vision projector is also incomplete here.
        File.WriteAllBytes(Path.Combine(dir.Path, "mmproj-gemma-4-E4B-it-F16.gguf"), fakeGguf);
        // One usable user model that is not in the catalog.
        File.WriteAllBytes(Path.Combine(dir.Path, "MyCustomModel.gguf"), fakeGguf);

        var items = ModelCatalog.BuildDownloadList(EngineKind.LlamaCpp, 32, 8, dir.Path);

        var recommended = Assert.Single(items, item => item.IsRecommended);
        Assert.Equal("Gemma 4 26B-A4B (UD-Q4_K_M)", recommended.Model.Name);

        // The partial catalog file is still downloadable (not marked installed).
        var catalogRow = Assert.Single(items, item => item.Model.Name == "Gemma 4 E4B (Q4_K_M)");
        Assert.False(catalogRow.IsInstalled);
        Assert.False(catalogRow.IsInstalledOnly);

        var customRow = Assert.Single(items, item => item.Model.Name == "MyCustomModel.gguf");
        Assert.True(customRow.IsInstalled);
        Assert.True(customRow.IsInstalledOnly);
        Assert.Equal(64, customRow.Model.SizeBytes);

        // Simulate a complete catalog download (matching all catalog file sizes): marked installed.
        var completeItems = ModelCatalog.BuildDownloadList(
            EngineKind.LlamaCpp, 32, 8, dir.Path,
            fileLengthProvider: name => name == "gemma-4-E4B-it-Q4_K_M.gguf" || name == "mmproj-gemma-4-E4B-it-F16.gguf"
                ? ModelCatalog.FindCatalogFileSize(EngineKind.LlamaCpp, name)
                : 64);
        var completeCatalogRow = Assert.Single(completeItems, item => item.Model.Name == "Gemma 4 E4B (Q4_K_M)");
        Assert.True(completeCatalogRow.IsInstalled);
        Assert.Single(completeItems, item => item.Model.Name == "MyCustomModel.gguf");

        // Everything fits the budget and no model/id/file appears twice.
        var budget = ModelCatalog.BudgetGb(32, 8);
        Assert.All(completeItems, item => Assert.True(item.Model.SizeGb <= budget || item.IsInstalledOnly));
        Assert.Equal(completeItems.Count, completeItems.Select(i => i.Model.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(completeItems.Count, completeItems.Select(i => i.Model.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void BuildDownloadList_SkipsBrokenNonCatalogInstalledFiles()
    {
        using var dir = new TestDirectory();
        File.WriteAllBytes(Path.Combine(dir.Path, "Broken.gguf"), new byte[64]); // no GGUF magic
        File.WriteAllBytes(Path.Combine(dir.Path, "Empty.basalt"), []);

        var llamaItems = ModelCatalog.BuildDownloadList(EngineKind.LlamaCpp, 32, 8, dir.Path);
        Assert.DoesNotContain(llamaItems, item => item.Model.Name == "Broken.gguf");

        var basaltItems = ModelCatalog.BuildDownloadList(EngineKind.Basalt, 32, 8, dir.Path);
        Assert.DoesNotContain(basaltItems, item => item.Model.Name == "Empty.basalt");
    }

    [Fact]
    public void IsUsableModelFile_ValidatesFormatAndPartialCatalogFiles()
    {
        using var dir = new TestDirectory();

        var missing = Path.Combine(dir.Path, "missing.gguf");
        Assert.False(ModelCatalog.IsUsableModelFile(EngineKind.LlamaCpp, missing));

        var empty = Path.Combine(dir.Path, "empty.gguf");
        File.WriteAllBytes(empty, []);
        Assert.False(ModelCatalog.IsUsableModelFile(EngineKind.LlamaCpp, empty));

        var shortGguf = Path.Combine(dir.Path, "short.gguf");
        File.WriteAllBytes(shortGguf, MakeFakeGguf(8));
        Assert.False(ModelCatalog.IsUsableModelFile(EngineKind.LlamaCpp, shortGguf));

        var wrongMagic = Path.Combine(dir.Path, "wrong.gguf");
        File.WriteAllBytes(wrongMagic, Enumerable.Repeat((byte)'X', 64).ToArray());
        Assert.False(ModelCatalog.IsUsableModelFile(EngineKind.LlamaCpp, wrongMagic));

        var validGguf = Path.Combine(dir.Path, "valid.gguf");
        File.WriteAllBytes(validGguf, MakeFakeGguf(64));
        Assert.True(ModelCatalog.IsUsableModelFile(EngineKind.LlamaCpp, validGguf));

        // A catalog file name that is smaller than its expected size is treated as unfinished.
        var partialCatalog = Path.Combine(dir.Path, "Qwen2.5-7B-Instruct-Q4_K_M.gguf");
        File.WriteAllBytes(partialCatalog, MakeFakeGguf(64));
        Assert.False(ModelCatalog.IsUsableModelFile(EngineKind.LlamaCpp, partialCatalog));

        var tinyBasalt = Path.Combine(dir.Path, "tiny.basalt");
        File.WriteAllBytes(tinyBasalt, new byte[8]);
        Assert.False(ModelCatalog.IsUsableModelFile(EngineKind.Basalt, tinyBasalt));

        var validBasalt = Path.Combine(dir.Path, "valid.basalt");
        File.WriteAllBytes(validBasalt, new byte[128]);
        Assert.True(ModelCatalog.IsUsableModelFile(EngineKind.Basalt, validBasalt));

        var partialCatalogBasalt = Path.Combine(dir.Path, "Qwen4-35B-A3B-NVFP4.basalt");
        File.WriteAllBytes(partialCatalogBasalt, new byte[128]);
        Assert.False(ModelCatalog.IsUsableModelFile(EngineKind.Basalt, partialCatalogBasalt));
    }

    [Fact]
    public void IsCompleteModelFile_RequiresExactExpectedSize()
    {
        Assert.True(ModelCatalog.IsCompleteModelFile(100, 100));
        Assert.False(ModelCatalog.IsCompleteModelFile(99, 100));
        Assert.False(ModelCatalog.IsCompleteModelFile(101, 100));
        Assert.True(ModelCatalog.IsCompleteModelFile(5, 0));
    }

    private static byte[] MakeFakeGguf(int length)
    {
        var bytes = new byte[length];
        bytes[0] = (byte)'G';
        bytes[1] = (byte)'G';
        bytes[2] = (byte)'U';
        bytes[3] = (byte)'F';
        return bytes;
    }

    [Fact]
    public void DeleteModelFiles_RemovesCatalogAndInstalledOnlyModelFiles()
    {
        using var dir = new TestDirectory();
        var sub = Path.Combine(dir.Path, "sub");
        Directory.CreateDirectory(sub);
        var first = Path.Combine(dir.Path, "model-01.basalt");
        var second = Path.Combine(sub, "model-02.basalt");
        var keep = Path.Combine(dir.Path, "other.gguf");
        File.WriteAllBytes(first, new byte[4]);
        File.WriteAllBytes(second, new byte[4]);
        File.WriteAllBytes(keep, new byte[4]);

        var service = new ModelDownloadService(new HttpClient(new FakeHandler(_ =>
            throw new InvalidOperationException("no HTTP"))));
        var catalogModel = TestModel(EngineKind.Basalt, "Split model", 8,
            new ModelFile("https://example.test/a", "model-01.basalt", 4),
            new ModelFile("https://example.test/b", "model-02.basalt", 4));

        var deleted = service.DeleteModelFiles(catalogModel, dir.Path, out var error);
        Assert.Equal(2, deleted);
        Assert.Null(error);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(keep));

        var installedOnly = new DownloadableModel(
            "installed:other.gguf", EngineKind.LlamaCpp, "other.gguf", "Already in the Models folder.",
            "Installed", 4, []);
        Assert.Equal(1, service.DeleteModelFiles(installedOnly, dir.Path, out error));
        Assert.Null(error);
        Assert.False(File.Exists(keep));

        Assert.Equal(0, service.DeleteModelFiles(installedOnly, dir.Path, out error));
        Assert.NotNull(error);
    }

    [Fact]
    public void BuildDownloadList_MultiFileModel_InstalledOnlyWhenAllPartsExist()
    {
        using var dir = new TestDirectory();
        var first = Path.Combine(dir.Path, "Qwen4-35B-A3B-UD-Q4_K_M-00001-of-00002.gguf");
        var second = Path.Combine(dir.Path, "Qwen4-35B-A3B-UD-Q4_K_M-00002-of-00002.gguf");
        File.WriteAllBytes(first, new byte[8]);

        var partial = ModelCatalog.BuildDownloadList(EngineKind.LlamaCpp, 128, 64, dir.Path);
        var partialRow = Assert.Single(partial, item => item.Model.Name == "Qwen4 35B-A3B (UD-Q4_K_M)");
        Assert.False(partialRow.IsInstalled);
        // Split shards are not listed as extra installed rows.
        Assert.DoesNotContain(partial, item => item.Model.Name.Contains("of-00002", StringComparison.OrdinalIgnoreCase));

        File.WriteAllBytes(second, new byte[8]);
        bool BothShardsComplete(string name) =>
            name is "Qwen4-35B-A3B-UD-Q4_K_M-00001-of-00002.gguf" or "Qwen4-35B-A3B-UD-Q4_K_M-00002-of-00002.gguf";
        var complete = ModelCatalog.BuildDownloadList(
            EngineKind.LlamaCpp, 128, 64, dir.Path,
            fileLengthProvider: name => BothShardsComplete(name)
                ? ModelCatalog.FindCatalogFileSize(EngineKind.LlamaCpp, name)
                : 8);
        var completeRow = Assert.Single(complete, item => item.Model.Name == "Qwen4 35B-A3B (UD-Q4_K_M)");
        Assert.True(completeRow.IsInstalled);
        Assert.Equal(1, complete.Count(item => item.Model.Name == "Qwen4 35B-A3B (UD-Q4_K_M)"));
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static DownloadableModel TestModel(EngineKind engine, string name, long size, params ModelFile[] files) =>
        new("test-model", engine, "Test model", "Test description", "Q4", size, files);

    private static HttpResponseMessage Respond(HttpContent content) =>
        new(HttpStatusCode.OK) { Content = content };

    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _onReport;

        public SyncProgress(Action<T> onReport) => _onReport = onReport;

        public void Report(T value) => _onReport(value);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class FakeContent : HttpContent
    {
        private readonly Func<Stream> _streamFactory;

        public FakeContent(long declaredLength, Func<Stream> streamFactory)
        {
            _streamFactory = streamFactory;
            Headers.ContentLength = declaredLength;
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_streamFactory());

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = Headers.ContentLength ?? 0;
            return length > 0;
        }
    }

    /// <summary>Returns one chunk, then waits forever (until the download token cancels).</summary>
    private sealed class ChunkThenWaitStream : Stream
    {
        private readonly int _chunkSize;
        private bool _emitted;

        public ChunkThenWaitStream(int chunkSize) => _chunkSize = chunkSize;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_emitted)
            {
                _emitted = true;
                var count = Math.Min(buffer.Length, _chunkSize);
                buffer.Span[..count].Fill(7);
                return count;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
