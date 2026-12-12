namespace CRA.FileService.Infrastructure.Extraction;

public sealed class DocumentExtractionOptions
{
    public const string SectionName = "DocumentExtraction";
    public int MaxCharacters { get; set; } = 4_000_000;
    public int MaxPdfPages { get; set; } = 1000;
    public int MaxArchiveEntries { get; set; } = 256;
    public long MaxExpandedBytes { get; set; } = 100L * 1024 * 1024;
    public int MaxCompressionRatio { get; set; } = 100;
    public int TimeoutSeconds { get; set; } = 45;
    public long MaxWorkerMemoryBytes { get; set; } = 512L * 1024 * 1024;
    public string WorkerAssemblyPath { get; set; } = string.Empty;
}
