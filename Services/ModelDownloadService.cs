using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

/// <summary>One file belonging to a downloadable model (all files are downloaded for a multi-file model).</summary>
public sealed record ModelFile(string Url, string FileName, long SizeBytes);

/// <summary>A model offered in the Download models window for one AI engine.</summary>
public sealed record DownloadableModel(
    string Id,
    EngineKind Engine,
    string Name,
    string Description,
    string Quant,
    long SizeBytes,
    IReadOnlyList<ModelFile> Files,
    bool CanOffloadToRam = true,
    double VramWeightGb = 0)
{
    /// <summary>
    /// Basalt dense (or GPU-only) models keep every weight on the graphics card;
    /// only mixture-of-experts packs can spill experts to system RAM.
    /// </summary>
    public bool RequiresVram => !CanOffloadToRam;

    /// <summary>Approximate size in GiB (the unit the PC-fit budget uses).</summary>
    public double SizeGb => SizeBytes / (1024d * 1024d * 1024d);

    /// <summary>
    /// Weights footprint actually placed in GPU VRAM (GiB) when known, e.g. from the
    /// engine's own loaded report for an STQ pack. 0 falls back to <see cref="SizeGb"/>.
    /// </summary>
    public double EffectiveVramWeightGb => VramWeightGb > 0 ? VramWeightGb : SizeGb;

    public string SizeText => ModelCatalog.FormatSize(SizeBytes);
}

/// <summary>Progress update reported while a model is downloaded or pulled.</summary>
public sealed record ModelDownloadProgress(string Message, double Percent)
{
    public bool IsIndeterminate => Percent < 0;
}

/// <summary>The model recommended for this PC's RAM/VRAM.</summary>
public sealed record ModelRecommendation(DownloadableModel Model, bool FitsComfortably, double BudgetGb);

/// <summary>One row of the Download models window: a catalog model and its badges.</summary>
public sealed record DownloadListItem(
    DownloadableModel Model,
    bool IsRecommended,
    bool IsInstalled,
    bool IsInstalledOnly = false);

/// <summary>
/// Curated, per-engine list of models the Download window can acquire:
/// Basalt (.basalt) and llama.cpp (.gguf). Each model appears once
/// (one standard 4-bit quant), with files/sizes verified on Hugging Face. The
/// window filters the list to models that fit this PC and marks the recommended one.
/// </summary>
public static class ModelCatalog
{
    private const double BytesPerGb = 1024d * 1024d * 1024d;

    private static readonly DownloadableModel[] BasaltModels =
    [
        Basalt(
            "basalt-gemma-4-12b-f8",
            "Gemma 4 12B (F8)",
            "Compact Gemma 4 instruction model for Basalt; fits mid-range PCs.",
            "F8",
            "jesdga/Gemma-4-Basalt",
            "Gemma-4-12B-it-F8.basalt",
            14386134288,
            canOffloadToRam: false),
        Basalt(
            "basalt-gemma-4-26b-a4b-nvfp4-f8",
            "Gemma 4 26B-A4B (NVFP4 F8)",
            "Gemma 4 26B mixture-of-experts model; strong quality and speed.",
            "NVFP4 F8",
            "jesdga/Gemma-4-Basalt",
            "Gemma-4-26B-A4B-it-NVFP4-F8.basalt",
            18425226881),
        Basalt(
            "basalt-muse-glimmer-1.5-30b-nvfp4",
            "Muse Glimmer 1.5 30B (NVFP4)",
            "Muse Glimmer 1.5 30B dense vision model in NVFP4.",
            "NVFP4",
            "jesdga/Muse-Glimmer-1.5-Basalt",
            "Muse-Glimmer-1.5-30B-NVFP4.basalt",
            19307681408,
            canOffloadToRam: false,
            vramWeightGb: 14.6),
        Basalt(
            "basalt-muse-glimmer-1.5-30b-stq-2.50bpw",
            "Muse Glimmer 1.5 30B (STQ 2.50bpw)",
            "Compressed dense vision model in STQ 2.50 bpw; fits a 16 GB card.",
            "STQ 2.50bpw",
            "florian862-art/Muse-Glimmer-1.5-30B-STQ-Basalt",
            "Muse-Glimmer-1.5-30B-STQ-2.50bpw-Attn3.00.basalt",
            13305826627,
            canOffloadToRam: false,
            vramWeightGb: 9.0),
        Basalt(
            "basalt-inkling-2-mini-nvfp4",
            "Inkling 2 Mini (NVFP4)",
            "Inkling 2 Mini mixture-of-experts model in 4-bit NVFP4.",
            "NVFP4",
            "jesdga/Inkling-2-Mini-Basalt",
            "Inkling-2-Mini-NVFP4-MX8.basalt",
            19606374189),
        Basalt(
            "basalt-qwen3.8-27b-nvfp4",
            "Qwen3.8 27B (NVFP4)",
            "Qwen3.8 27B dense model in NVFP4; good coding and reasoning.",
            "NVFP4",
            "jesdga/Qwen3.8-27B-Basalt",
            "Qwen3.8-27B-QUASAR-NVFP4.basalt",
            21149505930,
            canOffloadToRam: false),
        Basalt(
            "basalt-qwen3.6-35b-a3b-nvfp4",
            "Qwen3.6 35B-A3B (NVFP4)",
            "Qwen3.6 35B MoE (A3B) in NVFP4; fast for its quality.",
            "NVFP4",
            "jesdga/Qwen3.6-35B-A3B-Basalt",
            "Qwen3.6-35B-A3B-NVFP4.basalt",
            22642604981,
            canOffloadToRam: false),
        Basalt(
            "basalt-gemma-4-31b-nvfp4-f8",
            "Gemma 4 31B (NVFP4 F8)",
            "Larger Gemma 4 model; needs plenty of GPU/unified memory.",
            "NVFP4 F8",
            "jesdga/Gemma-4-Basalt",
            "Gemma-4-31B-it-NVFP4-F8.basalt",
            26128119876,
            canOffloadToRam: false),
        Basalt(
            "basalt-qwen4-35b-a3b-nvfp4",
            "Qwen4 35B-A3B (NVFP4)",
            "Qwen4 35B MoE (A3B) in NVFP4; the app's reference Basalt model.",
            "NVFP4",
            "jesdga/Qwen4-35B-A3B-Basalt",
            "Qwen4-35B-A3B-NVFP4.basalt",
            34384266513),
        Basalt(
            "basalt-mistral-5-nano-mxfp4",
            "Mistral 5 Nano (MXFP4)",
            "Mistral 5 Nano MoE in MXFP4; for workstation-class memory.",
            "MXFP4",
            "jesdga/Mistral-5-Nano-Basalt",
            "Mistral-5-Nano-Preview-MXFP4.basalt",
            59214119810),
        Basalt(
            "basalt-qwen4-35b-a3b-mxfp8",
            "Qwen4 35B-A3B (MXFP8)",
            "Highest-quality Qwen4 35B MoE (A3B) variant; needs ~64 GB memory.",
            "MXFP8",
            "jesdga/Qwen4-35B-A3B-Basalt",
            "Qwen4-35B-A3B-MXFP8.basalt",
            61871688510)
    ];

    private static readonly DownloadableModel[] LlamaCppModels =
    [
        Llama(
            "llamacpp-qwen2.5-1.5b-instruct-q4_k_m",
            "Qwen2.5 1.5B Instruct (Q4_K_M)",
            "Tiny, fast assistant model that runs on almost any PC.",
            "Qwen2.5-1.5B-Instruct-Q4_K_M.gguf",
            "bartowski/Qwen2.5-1.5B-Instruct-GGUF",
            986048768),
        Llama(
            "llamacpp-lfm3-1.7b-q4_k_m",
            "LFM3 1.7B (Q4_K_M)",
            "Liquid AI's fast, lightweight edge model for quick chat and tools.",
            "LFM3-1.7B-Q4_K_M.gguf",
            "LiquidAI/LFM3-1.7B-GGUF",
            1099627808),
        Llama(
            "llamacpp-qwen3.5-2b-q4_k_m",
            "Qwen3.5 2B (Q4_K_M)",
            "Qwen3.5 small model; quick answers on modest hardware.",
            "Qwen3.5-2B-Q4_K_M.gguf",
            "unsloth/Qwen3.5-2B-GGUF",
            1280835840),
        Llama(
            "llamacpp-gemma-2-2b-it-q4_k_m",
            "Gemma 2 2B Instruct (Q4_K_M)",
            "Small Google Gemma 2 chat model; good for low-memory PCs.",
            "gemma-2-2b-it-Q4_K_M.gguf",
            "bartowski/gemma-2-2b-it-GGUF",
            1708582752),
        Llama(
            "llamacpp-llama-3.2-3b-instruct-q4_k_m",
            "Llama 3.2 3B Instruct (Q4_K_M)",
            "Llama 3.2 small model; good general assistant on modest hardware.",
            "Llama-3.2-3B-Instruct-Q4_K_M.gguf",
            "bartowski/Llama-3.2-3B-Instruct-GGUF",
            2019377696),
        Llama(
            "llamacpp-qwen3.5-4b-q4_k_m",
            "Qwen3.5 4B (Q4_K_M)",
            "Entry-level Qwen3.5 model for fast coding help and summaries.",
            "Qwen3.5-4B-Q4_K_M.gguf",
            "unsloth/Qwen3.5-4B-GGUF",
            2740937888),
        Llama(
            "llamacpp-gemma-4-e2b-q4_k_m",
            "Gemma 4 E2B (Q4_K_M)",
            "Google's compact Gemma 4 vision model for laptops and small GPUs.",
            "gemma-4-E2B-it-Q4_K_M.gguf",
            "unsloth/gemma-4-E2B-it-GGUF",
            3106738272,
            Mmproj("unsloth/gemma-4-E2B-it-GGUF", "mmproj-gemma-4-E2B-it-F16.gguf", 985654080)),
        Llama(
            "llamacpp-mistral-7b-instruct-v0.3-q4_k_m",
            "Mistral 7B Instruct v0.3 (Q4_K_M)",
            "Well-known Mistral 7B instruction model.",
            "Mistral-7B-Instruct-v0.3-Q4_K_M.gguf",
            "bartowski/Mistral-7B-Instruct-v0.3-GGUF",
            4372812000),
        Llama(
            "llamacpp-qwen2.5-7b-instruct-q4_k_m",
            "Qwen2.5 7B Instruct (Q4_K_M)",
            "Strong 7B all-round chat and coding model.",
            "Qwen2.5-7B-Instruct-Q4_K_M.gguf",
            "bartowski/Qwen2.5-7B-Instruct-GGUF",
            4683074240),
        Llama(
            "llamacpp-llama-3.1-8b-instruct-q4_k_m",
            "Llama 3.1 8B Instruct (Q4_K_M)",
            "Meta's Llama 3.1 8B instruction model; solid 8B quality.",
            "Meta-Llama-3.1-8B-Instruct-Q4_K_M.gguf",
            "bartowski/Meta-Llama-3.1-8B-Instruct-GGUF",
            4920739232),
        Llama(
            "llamacpp-gemma-4-e4b-q4_k_m",
            "Gemma 4 E4B (Q4_K_M)",
            "Gemma 4 E4B multimodal model; fits in 8 GB VRAM with room for context.",
            "gemma-4-E4B-it-Q4_K_M.gguf",
            "unsloth/gemma-4-E4B-it-GGUF",
            4977171584,
            Mmproj("unsloth/gemma-4-E4B-it-GGUF", "mmproj-gemma-4-E4B-it-F16.gguf", 990372672)),
        Llama(
            "llamacpp-qwen3.5-9b-q4_k_m",
            "Qwen3.5 9B (Q4_K_M)",
            "Mid-range Qwen3.5 model for daily coding and summarization.",
            "Qwen3.5-9B-Q4_K_M.gguf",
            "unsloth/Qwen3.5-9B-GGUF",
            5680522464),
        Llama(
            "llamacpp-gemma-4-12b-q4_k_m",
            "Gemma 4 12B (Q4_K_M)",
            "Strong all-rounder with vision and tool calling for mid-range PCs.",
            "gemma-4-12b-it-Q4_K_M.gguf",
            "unsloth/gemma-4-12b-it-GGUF",
            7121861440,
            Mmproj("unsloth/gemma-4-12b-it-GGUF", "mmproj-gemma-4-12b-it-F16.gguf", 175115840)),
        Llama(
            "llamacpp-qwen2.5-14b-instruct-q4_k_m",
            "Qwen2.5 14B Instruct (Q4_K_M)",
            "Larger Qwen2.5 model for PCs with plenty of RAM/VRAM.",
            "Qwen2.5-14B-Instruct-Q4_K_M.gguf",
            "bartowski/Qwen2.5-14B-Instruct-GGUF",
            8988110976),
        Llama(
            "llamacpp-muse-glimmer-1.5-30b-ud-q4_k_xl",
            "Muse Glimmer 1.5 30B (UD-Q4_K_XL)",
            "Meta's conversational and agentic model in dynamic 4-bit GGUF.",
            "Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf",
            "unsloth/Muse-Glimmer-1.5-30B-GGUF",
            15686273120),
        Llama(
            "llamacpp-qwen3.8-27b-ud-q4_k_m",
            "Qwen3.8 27B (UD-Q4_K_M)",
            "Top local dense model for coding, reasoning and research.",
            "Qwen3.8-27B-UD-Q4_K_M.gguf",
            "unsloth/Qwen3.8-27B-GGUF",
            16564259744),
        Llama(
            "llamacpp-inkling-2-mini-ud-q4_k_m",
            "Inkling 2 Mini (UD-Q4_K_M)",
            "Inkling 2 Mini 26B-A3B multimodal MoE for fast local agent tasks.",
            "Inkling-2-Mini-UD-Q4_K_M.gguf",
            "unsloth/Inkling-2-Mini-GGUF",
            16610544608),
        Llama(
            "llamacpp-gemma-4-26b-a4b-ud-q4_k_m",
            "Gemma 4 26B-A4B (UD-Q4_K_M)",
            "Gemma 4 26B MoE (4B active): fast even partially offloaded to RAM.",
            "gemma-4-26B-A4B-it-UD-Q4_K_M.gguf",
            "unsloth/gemma-4-26B-A4B-it-GGUF",
            16947541728,
            Mmproj("unsloth/gemma-4-26B-A4B-it-GGUF", "mmproj-gemma-4-26B-A4B-it-F16.gguf", 1193058784)),
        Llama(
            "llamacpp-nemotron-3.5-lightning-30b-a3b-ud-q4_k_m",
            "Nemotron 3.5 Lightning 30B-A3B (UD-Q4_K_M)",
            "NVIDIA's hybrid Mamba-Transformer MoE for long-context agent tasks.",
            "NVIDIA-Nemotron-3.5-Lightning-30B-A3B-UD-Q4_K_M.gguf",
            "unsloth/NVIDIA-Nemotron-3.5-Lightning-30B-A3B-GGUF",
            25266255936),
        new(
            "llamacpp-qwen4-35b-a3b-ud-q4_k_m",
            EngineKind.LlamaCpp,
            "Qwen4 35B-A3B (UD-Q4_K_M)",
            "Qwen4 35B MoE (3B active) in dynamic 4-bit; strong on 16 GB+ VRAM and 32 GB+ RAM.",
            "UD-Q4_K_M",
            35184587040,
            [
                new(
                    "https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF/resolve/main/UD-Q4_K_M/Qwen4-35B-A3B-UD-Q4_K_M-00001-of-00002.gguf",
                    "Qwen4-35B-A3B-UD-Q4_K_M-00001-of-00002.gguf",
                    23664328800),
                new(
                    "https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF/resolve/main/UD-Q4_K_M/Qwen4-35B-A3B-UD-Q4_K_M-00002-of-00002.gguf",
                    "Qwen4-35B-A3B-UD-Q4_K_M-00002-of-00002.gguf",
                    11520258240)
            ])
    ];

    private static readonly DownloadableModel[] StrataModels =
    [
        Strata(
            "strata-glimmer-1.5-30b-gsq-iq3_s",
            "Muse Glimmer 1.5 30B (GSQ-RCO IQ3_S)",
            "Strata compact dense vision model (~3.24 bpw) for 16-24 GB cards; includes DFlash-2 drafter and vision projector.",
            "GSQ-RCO IQ3_S",
            StrataFile("ISTA-DASLab/Muse-Glimmer-1.5-30B-GSQ-RCO-GGUF", "50d3ef7c9a9df569ab7ada95cb9bd816bb9279e1",
                "Muse-Glimmer-1.5-30B-GSQ-RCO-IQ3_S.gguf", 13442362880),
            StrataFile("ISTA-DASLab/Muse-Glimmer-1.5-30B-GSQ-RCO-GGUF", "50d3ef7c9a9df569ab7ada95cb9bd816bb9279e1",
                "dflash-Muse-Glimmer-1.5-30B-Q4_K.gguf", 1645665280),
            StrataFile("ISTA-DASLab/Muse-Glimmer-1.5-30B-GSQ-RCO-GGUF", "50d3ef7c9a9df569ab7ada95cb9bd816bb9279e1",
                "mmproj-Muse-Glimmer-1.5-30B-Q8_0.gguf", 2055298080)),
        Strata(
            "strata-glimmer-1.5-30b-gsq-iq3_xxs",
            "Muse Glimmer 1.5 30B (GSQ-RCO IQ3_XXS)",
            "Strata compact dense vision model (~3.00 bpw) for 16 GB cards; includes DFlash-2 drafter and vision projector.",
            "GSQ-RCO IQ3_XXS",
            StrataFile("ISTA-DASLab/Muse-Glimmer-1.5-30B-GSQ-RCO-GGUF", "50d3ef7c9a9df569ab7ada95cb9bd816bb9279e1",
                "Muse-Glimmer-1.5-30B-GSQ-RCO-IQ3_XXS.gguf", 12627774976),
            StrataFile("ISTA-DASLab/Muse-Glimmer-1.5-30B-GSQ-RCO-GGUF", "50d3ef7c9a9df569ab7ada95cb9bd816bb9279e1",
                "dflash-Muse-Glimmer-1.5-30B-Q4_K.gguf", 1645665280),
            StrataFile("ISTA-DASLab/Muse-Glimmer-1.5-30B-GSQ-RCO-GGUF", "50d3ef7c9a9df569ab7ada95cb9bd816bb9279e1",
                "mmproj-Muse-Glimmer-1.5-30B-Q8_0.gguf", 2055298080)),
        Strata(
            "strata-qwen3.6-35b-a3b-ud-q4_k_xl",
            "Qwen3.6 35B-A3B (UD-Q4_K_XL)",
            "Strata 4-bit dynamic MoE model with MTP drafter and vision projector; fits 32 GB RAM / 16 GB VRAM.",
            "UD-Q4_K_XL",
            StrataFile("unsloth/Qwen3.6-35B-A3B-MTP-GGUF", "5bc3e238d916f48a861bac2f8a1990a0e9b7e98d",
                "Qwen3.6-35B-A3B-UD-Q4_K_XL.gguf", 22853663008),
            StrataFile("unsloth/Qwen3.6-35B-A3B-MTP-GGUF", "5bc3e238d916f48a861bac2f8a1990a0e9b7e98d",
                "mmproj-F16.gguf", 899283584)),
        Strata(
            "strata-ornith-1.5-35b-a3b-q4_k_m",
            "Ornith 1.5 35B-A3B (Q4_K_M)",
            "Strata 4-bit MoE model with MTP drafter and vision projector; fits 32 GB RAM / 16 GB VRAM.",
            "Q4_K_M",
            StrataFile("ornith-ai/Ornith-1.5-35B-A3B-GGUF", "12393612fd4f730ff5aadc23e9b8f9648aa49ceb",
                "Ornith-1.5-35B-Q4_K_M.gguf", 21713463040),
            StrataFile("ornith-ai/Ornith-1.5-35B-A3B-GGUF", "12393612fd4f730ff5aadc23e9b8f9648aa49ceb",
                "mmproj-Ornith-1.5-35B-BF16.gguf", 902822240))
    ];

    private static ModelFile StrataFile(string repo, string revision, string fileName, long sizeBytes) =>
        new($"https://huggingface.co/{repo}/resolve/{revision}/{fileName}", fileName, sizeBytes);

    private static DownloadableModel Strata(
        string id, string name, string description, string quant, params ModelFile[] files) =>
        new(
            id,
            EngineKind.Strata,
            name,
            description,
            quant,
            files.Sum(file => file.SizeBytes),
            files);

    private static DownloadableModel Basalt(
        string id, string name, string description, string quant,
        string repo, string fileName, long sizeBytes, bool canOffloadToRam = true,
        double vramWeightGb = 0) =>
        new(
            id,
            EngineKind.Basalt,
            name,
            description,
            quant,
            sizeBytes,
            [new($"https://huggingface.co/{repo}/resolve/main/{fileName}", fileName, sizeBytes)],
            canOffloadToRam,
            vramWeightGb);

    private static DownloadableModel Llama(
        string id, string name, string description,
        string fileName, string repo, long sizeBytes,
        params ModelFile[] extraFiles)
    {
        var files = new List<ModelFile>
        {
            new($"https://huggingface.co/{repo}/resolve/main/{fileName}", fileName, sizeBytes)
        };
        files.AddRange(extraFiles);
        return new(
            id,
            EngineKind.LlamaCpp,
            name,
            description,
            "Q4_K_M",
            sizeBytes,
            files);
    }

    /// <summary>Vision projector for a multimodal GGUF; saved under a model-specific name.</summary>
    private static ModelFile Mmproj(string repo, string fileName, long sizeBytes) =>
        new($"https://huggingface.co/{repo}/resolve/main/mmproj-F16.gguf", fileName, sizeBytes);

    private static DownloadLinkOverrideStore? _activeLinkOverrides;

    /// <summary>
    /// Installs the persisted link-repair store used by <see cref="GetModels(EngineKind)"/>
    /// and every catalog helper built on it. Called once when the app shell starts.
    /// </summary>
    public static void UseLinkOverrides(DownloadLinkOverrideStore? overrides) => _activeLinkOverrides = overrides;

    internal static DownloadLinkOverrideStore? ActiveLinkOverrides => _activeLinkOverrides;

    /// <summary>Curated downloadable models for the engine, with health-check repairs applied.</summary>
    public static IReadOnlyList<DownloadableModel> GetModels(EngineKind kind) =>
        ApplyLinkOverrides(kind, GetRawModels(kind), _activeLinkOverrides);

    /// <summary>Catalog models after applying a specific repair store (used by the health check).</summary>
    internal static IReadOnlyList<DownloadableModel> GetModels(EngineKind kind, DownloadLinkOverrideStore? overrides) =>
        ApplyLinkOverrides(kind, GetRawModels(kind), overrides);

    private static IReadOnlyList<DownloadableModel> GetRawModels(EngineKind kind) => kind switch
    {
        EngineKind.Basalt => BasaltModels,
        EngineKind.LlamaCpp => LlamaCppModels,
        EngineKind.Strata => StrataModels,
        _ => []
    };

    private static IReadOnlyList<DownloadableModel> ApplyLinkOverrides(
        EngineKind kind,
        IReadOnlyList<DownloadableModel> models,
        DownloadLinkOverrideStore? overrides)
    {
        if (overrides is null || overrides.Count == 0) return models;

        var result = new List<DownloadableModel>(models.Count);
        foreach (var model in models)
        {
            var files = new List<ModelFile>(model.Files.Count);
            long totalSize = 0;
            var removed = false;
            var changed = false;

            foreach (var file in model.Files)
            {
                if (overrides.TryGet(kind, file.FileName, out var linkOverride))
                {
                    if (linkOverride.Removed)
                    {
                        // A model is only offered while every file it needs is available.
                        removed = true;
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(linkOverride.ReplacementUrl))
                    {
                        var size = linkOverride.ReplacementSizeBytes > 0
                            ? linkOverride.ReplacementSizeBytes
                            : file.SizeBytes;
                        files.Add(new ModelFile(linkOverride.ReplacementUrl!, file.FileName, size));
                        totalSize += size;
                        changed = true;
                        continue;
                    }
                }

                files.Add(file);
                totalSize += file.SizeBytes;
            }

            if (removed) continue;
            result.Add(changed
                ? model with { Files = files, SizeBytes = totalSize }
                : model);
        }

        return result;
    }

    /// <summary>Usable memory budget for llama.cpp in GiB: VRAM + half the system RAM, with 15% headroom for KV cache/runtime.</summary>
    public static double BudgetGb(double ramGb, double vramGb) =>
        (Math.Max(0, vramGb) + Math.Max(0, ramGb) * 0.5) * 0.85;

    /// <summary>
    /// Memory budget for Basalt mixture-of-experts packs in GiB: experts that do not
    /// fit in VRAM spill into system RAM (the engine also keeps non-expert weights
    /// in VRAM and can page cold weights from the model file). Uses all system RAM
    /// with 20% headroom for Windows, the app and KV/workspace.
    /// </summary>
    public static double BasaltMoeBudgetGb(double ramGb, double vramGb) =>
        (Math.Max(0, vramGb) + Math.Max(0, ramGb)) * 0.8;

    /// <summary>The memory budget that applies to a model of this engine.</summary>
    public static double BudgetFor(EngineKind engine, double ramGb, double vramGb) =>
        engine == EngineKind.Basalt ? BasaltMoeBudgetGb(ramGb, vramGb) : BudgetGb(ramGb, vramGb);

    /// <summary>
    /// VRAM available for a Basalt model that cannot spill weights to system RAM
    /// (dense or GPU-only packs). The remaining 10% covers the KV cache, workspace
    /// and the engine's own VRAM reserve (what the "weights do not fit a 16 GB card"
    /// guidance in the Basalt model docs requires).
    /// </summary>
    public static double DenseVramBudgetGb(double vramGb) => Math.Max(0, vramGb) * 0.9;

    /// <summary>
    /// True when <paramref name="model"/> can actually be loaded on a PC with this
    /// much RAM/VRAM. Dense Basalt models must fit in VRAM; mixture-of-experts Basalt
    /// models can spill experts to system RAM and use the combined memory budget.
    /// Unknown specs accept every model (the list is never empty).
    /// </summary>
    public static bool FitsMemory(DownloadableModel model, double ramGb, double vramGb)
    {
        if (model.SizeGb <= 0) return true;
        if (ramGb <= 0 && vramGb <= 0) return true;
        if (model.CanOffloadToRam)
        {
            return model.SizeGb <= BudgetFor(model.Engine, ramGb, vramGb);
        }

        return vramGb > 0 && model.SizeGb <= DenseVramBudgetGb(vramGb);
    }

    /// <summary>
    /// Models for this engine that can fit this PC's memory (smallest first).
    /// Models larger than the available memory are removed; when nothing fits (or
    /// specs are unknown), the smallest model is offered so the list is never empty.
    /// </summary>
    public static IReadOnlyList<DownloadableModel> GetCompatibleModels(EngineKind kind, double ramGb, double vramGb)
    {
        var models = GetModels(kind);
        if (models.Count == 0) return models;
        var ordered = models.OrderBy(m => m.SizeBytes).ToList();
        if (ramGb <= 0 && vramGb <= 0) return ordered;

        var fitting = ordered.Where(m => FitsMemory(m, ramGb, vramGb)).ToList();
        return fitting.Count > 0 ? fitting : [ordered[0]];
    }

    /// <summary>
    /// Picks the model that best fits this PC: the largest whose size fits the usable
    /// memory for its architecture (dense Basalt models must fit VRAM; MoE packs may
    /// use VRAM + system RAM; llama.cpp uses VRAM + half RAM, with headroom for the
    /// KV cache/runtime). When none fit, the smallest listed model is recommended
    /// (<see cref="ModelRecommendation.FitsComfortably"/> is false).
    /// </summary>
    public static ModelRecommendation? Recommend(EngineKind kind, double ramGb, double vramGb)
    {
        var models = GetModels(kind);
        if (models.Count == 0) return null;

        var budgetGb = BudgetFor(kind, ramGb, vramGb);
        var knownSpecs = ramGb > 0 || vramGb > 0;
        var fitting = knownSpecs
            ? models
                .Where(m => m.SizeGb > 0 && FitsMemory(m, ramGb, vramGb))
                .OrderByDescending(m => m.SizeGb)
                .FirstOrDefault()
            : null;
        if (fitting is not null) return new ModelRecommendation(fitting, true, budgetGb);

        var smallest = models.OrderBy(m => m.SizeBytes).First();
        return new ModelRecommendation(smallest, false, budgetGb);
    }

    /// <summary>Finds the catalog entry whose file matches <paramref name="path"/> (or null for custom files).</summary>
    public static DownloadableModel? FindCatalogModel(EngineKind engine, string? path)
    {
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        return GetModels(engine).FirstOrDefault(model =>
            model.Files.Any(file => string.Equals(file.FileName, fileName, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Explains why a selected Basalt model cannot start on this PC, or returns null
    /// when it can be attempted. Dense Basalt packs keep every weight on the GPU, so
    /// a card with less VRAM than the pack needs fails at load ("out of device memory
    /// for ... weights"). The app reports that plainly instead of launching an engine
    /// that exits immediately.
    /// </summary>
    public static string? LaunchBlockedReason(EngineKind engine, string? modelPath, double vramGb)
    {
        if (engine != EngineKind.Basalt) return null;
        var model = FindCatalogModel(engine, modelPath);
        if (model is null || model.CanOffloadToRam || model.SizeGb <= 0) return null;
        if (vramGb > 0 && model.SizeGb <= DenseVramBudgetGb(vramGb)) return null;

        var gpu = vramGb > 0
            ? $"this PC's GPU has about {vramGb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} GB of VRAM"
            : "no discrete GPU VRAM was detected on this PC";
        return $"{model.Name} is a dense Basalt model, so its weights must stay in GPU memory and cannot spill to system RAM. " +
               $"It needs roughly {model.SizeGb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} GB, but {gpu}. " +
               "Choose a smaller dense model or a mixture-of-experts model such as Qwen4 35B-A3B.";
    }

    /// <summary>Minimum size accepted for a .basalt model file (pure sanity check for empty/tiny stubs).</summary>
    public const int MinimumBasaltModelBytes = 64;

    /// <summary>Minimum size accepted for a .gguf model file (GGUF header: magic + version + counts).</summary>
    public const int MinimumGgufHeaderBytes = 24;

    /// <summary>Expected catalog byte size of a model file name for the engine, or 0 when unknown.</summary>
    public static long FindCatalogFileSize(EngineKind engine, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return 0;
        foreach (var model in GetModels(engine))
        {
            foreach (var file in model.Files)
            {
                if (string.Equals(file.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return file.SizeBytes;
                }
            }
        }

        return 0;
    }

    /// <summary>True when a file's length matches the expected catalog size (unknown expected size accepts any length).</summary>
    public static bool IsCompleteModelFile(long actualLength, long expectedLength) =>
        expectedLength <= 0 || actualLength == expectedLength;

    /// <summary>
    /// True when <paramref name="path"/> looks like a real model file for the engine:
    /// non-empty and large enough, with a "GGUF" magic header for llama.cpp, and not
    /// smaller than the known catalog size for a catalog file (catches unfinished downloads).
    /// </summary>
    public static bool IsUsableModelFile(EngineKind engine, string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0) return false;

            var fileName = Path.GetFileName(path);
            var expected = FindCatalogFileSize(engine, fileName);

            if (engine is EngineKind.LlamaCpp or EngineKind.Strata)
            {
                if (info.Length < MinimumGgufHeaderBytes) return false;
                Span<byte> magic = stackalloc byte[4];
                using (var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Read(magic) != 4 ||
                        magic[0] != (byte)'G' || magic[1] != (byte)'G' ||
                        magic[2] != (byte)'U' || magic[3] != (byte)'F')
                    {
                        return false;
                    }
                }

                return expected <= 0 || info.Length >= expected;
            }

            if (engine == EngineKind.Basalt)
            {
                if (info.Length < MinimumBasaltModelBytes) return false;
                return expected <= 0 || info.Length >= expected;
            }

            return info.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Builds the Download window list for this PC: compatible catalog models (one row
    /// each, recommended model flagged) plus already-installed models. Installed catalog
    /// models keep their single row and get the installed flag only when their files are
    /// complete (matching the expected catalog size); truncated/partial files are not
    /// shown as installed. Catalog models that do not fit this hardware are omitted
    /// entirely (even when installed). Other usable installed files that are not in the
    /// catalog get an installed-only row, so nothing is duplicated.
    /// </summary>
    public static IReadOnlyList<DownloadListItem> BuildDownloadList(
        EngineKind engine,
        double ramGb,
        double vramGb,
        string? modelsFolder,
        Func<string, long>? fileLengthProvider = null)
    {
        var compatible = GetCompatibleModels(engine, ramGb, vramGb);
        var recommendation = Recommend(engine, ramGb, vramGb);

        var installedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (engine is EngineKind.Basalt or EngineKind.LlamaCpp or EngineKind.Strata)
        {
            var extension = EngineCatalog.Get(engine).ModelExtension;
            foreach (var file in EnumerateInstalledModelFiles(modelsFolder, extension))
            {
                installedPaths[Path.GetFileName(file)] = file;
            }
        }

        long LengthOf(string fileName, string path)
        {
            if (fileLengthProvider is not null)
            {
                try { return fileLengthProvider(fileName); }
                catch { return -1; }
            }

            try { return new FileInfo(path).Length; }
            catch { return -1; }
        }

        bool IsInstalledCatalogModel(DownloadableModel model)
        {
            if (model.Files.Count == 0) return false;
            foreach (var file in model.Files)
            {
                if (!installedPaths.TryGetValue(file.FileName, out var path)) return false;
                var length = LengthOf(file.FileName, path);
                if (!IsCompleteModelFile(length, file.SizeBytes)) return false;
            }

            return true;
        }

        var rows = new List<DownloadListItem>();
        var catalogNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allCatalogNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in GetModels(engine))
        {
            foreach (var file in model.Files) allCatalogNames.Add(file.FileName);
        }

        foreach (var model in compatible)
        {
            foreach (var file in model.Files) catalogNames.Add(file.FileName);
            var installed = IsInstalledCatalogModel(model);
            var recommended = recommendation is not null &&
                              string.Equals(model.Id, recommendation.Model.Id, StringComparison.Ordinal);
            rows.Add(new DownloadListItem(model, recommended, installed));
        }

        if (engine is EngineKind.Basalt or EngineKind.LlamaCpp or EngineKind.Strata)
        {
            foreach (var fileName in installedPaths.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (catalogNames.Contains(fileName)) continue;
                // A catalog model filtered out as incompatible must not reappear as
                // an "installed only" row: the list shows compatible models only.
                if (allCatalogNames.Contains(fileName)) continue;
                if (IsSkippedInstalledFile(engine, fileName)) continue;
                var path = installedPaths[fileName];
                if (!IsUsableModelFile(engine, path)) continue;

                var size = LengthOf(fileName, path);
                if (size < 0) size = 0;

                var model = new DownloadableModel(
                    "installed:" + fileName,
                    engine,
                    fileName,
                    "Already in the Models folder.",
                    "Installed",
                    size,
                    []);
                rows.Add(new DownloadListItem(model, false, true, IsInstalledOnly: true));
            }
        }

        return rows
            .GroupBy(row => row.Model.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static bool IsSkippedInstalledFile(EngineKind engine, string fileName)
    {
        if (engine is not (EngineKind.LlamaCpp or EngineKind.Strata)) return false;
        if (fileName.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)) return true;
        var split = Regex.Match(fileName, @"-(\d{5})-of-\d{5}\.gguf$", RegexOptions.IgnoreCase);
        return split.Success && split.Groups[1].Value != "00001";
    }

    private static IEnumerable<string> EnumerateInstalledModelFiles(string? modelsFolder, string extension)
    {
        if (string.IsNullOrWhiteSpace(modelsFolder) || !Directory.Exists(modelsFolder)) yield break;

        var pending = new Stack<string>();
        pending.Push(modelsFolder);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] files;
            string[] subdirs;
            try
            {
                files = Directory.GetFiles(dir, "*." + extension);
                subdirs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var file in files) yield return file;

            foreach (var subdir in subdirs)
            {
                var name = Path.GetFileName(subdir);
                if (name.Equals(".venv", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                pending.Push(subdir);
            }
        }
    }

    /// <summary>Human-readable "32 GB RAM, 8 GB VRAM" (or integrated / no GPU) basis text.</summary>
    public static string DescribePc(double ramGb, double vramGb, bool hasGpu)
    {
        var basis = ramGb > 0 ? $"{ramGb.ToString("0.#", CultureInfo.InvariantCulture)} GB RAM" : "RAM unknown";
        basis += vramGb > 0
            ? $", {vramGb.ToString("0.#", CultureInfo.InvariantCulture)} GB VRAM"
            : hasGpu ? ", integrated GPU (shared RAM)" : ", no GPU detected";
        return basis;
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / BytesPerGb:0.0} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024d):0} MB";
        if (bytes >= 1024) return $"{bytes / 1024d:0} KB";
        return $"{bytes} B";
    }
}

/// <summary>
/// Downloads models for the selected AI engine into the models folder:
/// Basalt (.basalt) and llama.cpp (.gguf) files go through HTTPS into a temporary
/// file and are moved into place atomically. Partial files are removed on failure
/// or cancel.
/// </summary>
public sealed class ModelDownloadService
{
    /// <summary>Safety cap for a single model file (the listed Basalt models top out around 58 GiB).</summary>
    public const long MaxModelFileBytes = 128L * 1024 * 1024 * 1024;

    private static readonly HttpClient SharedHttp = CreateHttp();
    private readonly HttpClient _http;

    public ModelDownloadService() : this(SharedHttp) { }

    internal ModelDownloadService(HttpClient http)
    {
        _http = http;
    }

    private static HttpClient CreateHttp()
    {
        // Large model files can take many minutes; cancellation still stops them promptly.
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LocalAiServer");
        return client;
    }

    /// <summary>
    /// Acquires <paramref name="model"/> into <paramref name="modelsFolder"/> and
    /// returns the saved file path(s). An existing destination file is kept and
    /// reported as already downloaded.
    /// </summary>
    public async Task<IReadOnlyList<string>> DownloadAsync(
        DownloadableModel model,
        string modelsFolder,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrWhiteSpace(modelsFolder))
        {
            throw new InvalidOperationException("The Models folder is empty. Choose a folder in Settings -> General.");
        }

        var root = Path.GetFullPath(modelsFolder);
        Directory.CreateDirectory(root);
        CleanupStaleTempFiles(root);

        if (model.Files.Count == 0)
        {
            throw new InvalidOperationException("This model has no download files.");
        }

        var results = new List<string>();
        foreach (var file in model.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException("Model downloads must use HTTPS.");
            }

            var fileName = Path.GetFileName(file.FileName);
            if (string.IsNullOrWhiteSpace(fileName) ||
                !string.Equals(fileName, file.FileName, StringComparison.Ordinal) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new InvalidOperationException("Invalid model file name.");
            }

            var destination = Path.Combine(root, fileName);
            if (File.Exists(destination))
            {
                long existingLength;
                try { existingLength = new FileInfo(destination).Length; }
                catch { existingLength = -1; }

                if (file.SizeBytes > 0 && existingLength != file.SizeBytes)
                {
                    // A file left half-downloaded (or truncated) is removed and acquired again.
                    TryDelete(destination);
                    if (File.Exists(destination))
                    {
                        throw new InvalidOperationException(
                            $"The incomplete model file \"{fileName}\" could not be removed. " +
                            "Close any program using it and try again.");
                    }

                    progress?.Report(new ModelDownloadProgress(
                        $"Removed incomplete {fileName}; downloading it again…", 0));
                }
                else
                {
                    progress?.Report(new ModelDownloadProgress($"{fileName} is already in the Models folder.", 100));
                    results.Add(destination);
                    continue;
                }
            }

            await DownloadFileAsync(model, file, root, destination, progress, ct).ConfigureAwait(false);
            results.Add(destination);
        }

        return results;
    }

    /// <summary>
    /// Permanently deletes the downloaded model file(s) for <paramref name="model"/>
    /// from the Models folder (recursively, matching the file names). Returns how many
    /// files were removed; <paramref name="error"/> describes failures or no matches.
    /// </summary>
    public int DeleteModelFiles(DownloadableModel model, string modelsFolder, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(modelsFolder) || !Directory.Exists(modelsFolder))
        {
            error = "The Models folder does not exist.";
            return 0;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in model.Files)
        {
            var name = Path.GetFileName(file.FileName);
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
        }
        if (names.Count == 0 && !string.IsNullOrWhiteSpace(model.Name))
        {
            var name = Path.GetFileName(model.Name);
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
        }
        if (names.Count == 0)
        {
            error = "No model file name is known.";
            return 0;
        }

        var deleted = 0;
        var failures = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(modelsFolder, "*", SearchOption.AllDirectories))
            {
                if (!names.Contains(Path.GetFileName(path))) continue;
                try
                {
                    File.Delete(path);
                    deleted++;
                }
                catch (Exception ex)
                {
                    failures.Add($"{Path.GetFileName(path)}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            failures.Add(ex.Message);
        }

        if (failures.Count > 0)
        {
            error = string.Join("; ", failures.Take(3));
        }
        else if (deleted == 0)
        {
            error = "No matching model files were found in the Models folder.";
        }

        return deleted;
    }

    /// <summary>
    /// Convenience: recommends the model that best fits this PC and downloads it with
    /// <see cref="DownloadAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<string>> DownloadRecommendedAsync(
        EngineKind engine,
        double ramGb,
        double vramGb,
        string modelsFolder,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var recommendation = ModelCatalog.Recommend(engine, ramGb, vramGb)
            ?? throw new InvalidOperationException(
                $"No downloadable models are listed for {EngineCatalog.Get(engine).DisplayName}.");
        return await DownloadAsync(recommendation.Model, modelsFolder, progress, ct).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(
        DownloadableModel model,
        ModelFile file,
        string root,
        string destination,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (file.SizeBytes > MaxModelFileBytes)
        {
            throw new InvalidOperationException("The model file is too large to download.");
        }

        var temp = Path.Combine(root, ".download-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var response = await _http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength is long declared && declared > 0
                ? declared
                : file.SizeBytes;
            if (total > MaxModelFileBytes)
            {
                throw new InvalidOperationException("The model file is too large to download.");
            }

            progress?.Report(new ModelDownloadProgress($"Downloading {model.Name} ({file.FileName})…", 0));
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                var lastPercent = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (received > MaxModelFileBytes)
                    {
                        throw new InvalidOperationException("The model file is too large to download.");
                    }

                    if (total > 0)
                    {
                        var percent = Math.Min(99.0, received * 100.0 / total);
                        if ((int)percent != lastPercent)
                        {
                            lastPercent = (int)percent;
                            progress?.Report(new ModelDownloadProgress(
                                $"Downloading {model.Name} ({file.FileName})… {percent:0}%", percent));
                        }
                    }
                }

                if (total > 0 && received != total)
                {
                    throw new IOException("The download ended before the whole file was received.");
                }
            }

            // Atomic move: a partially written file is never visible as the model file.
            File.Move(temp, destination, overwrite: false);
            progress?.Report(new ModelDownloadProgress($"Downloaded {file.FileName}.", 100));
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Removes leftover ".download-*" temp files from earlier interrupted downloads.</summary>
    private static void CleanupStaleTempFiles(string root)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, ".download-*"))
            {
                TryDelete(path);
            }
        }
        catch
        {
            // Best effort: a locked/vanished temp file must not stop a new download.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best effort temp cleanup.
        }
    }
}
