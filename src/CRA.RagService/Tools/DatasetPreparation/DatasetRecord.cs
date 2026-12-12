namespace CRA.RagService.DatasetPreparation;

public sealed record FieldMapping(string Id, string Text, string? Title = null, string? Url = null);

public sealed record DatasetRecord(string SourceId, string Content, string? Title, string? Url);
