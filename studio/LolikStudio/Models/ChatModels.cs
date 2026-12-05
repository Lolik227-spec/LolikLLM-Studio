using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace LolikStudio.Models;

public sealed class ChatSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string? ModelId { get; set; }
    public string SystemPrompt { get; set; } = "";
    public double Temperature { get; set; } = 0.7;
    public double TopP { get; set; } = 0.95;
    public int TopK { get; set; } = 40;
    public int MaxTokens { get; set; } = 1024;
    public int ContextSize { get; set; } = 65536;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class StoredMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ChatId { get; set; } = "";
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    public string Reasoning { get; set; } = "";
    public string? Model { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public int? Tokens { get; set; }
    public double? Tps { get; set; }
    public double? ElapsedMs { get; set; }
    // Optional generation telemetry (server-reported). Null for older history files.
    public bool? TpsEstimated { get; set; }
    public double? PromptTps { get; set; }
    public double? DraftN { get; set; }
    public double? DraftNAccepted { get; set; }
    public long Seq { get; set; }
    public List<AttachmentData> Attachments { get; set; } = new();
}

public sealed class AttachmentData
{
    public string Name { get; set; } = "";
    public bool IsImage { get; set; }
    public string? Text { get; set; }
    public string? DataUrl { get; set; }
    public long SizeBytes { get; set; }
}

public sealed class ChatExport
{
    [JsonPropertyName("format")] public string Format { get; set; } = "lolik-chat-v1";
    [JsonPropertyName("chat")] public ChatSession Chat { get; set; } = new();
    [JsonPropertyName("messages")] public List<StoredMessage> Messages { get; set; } = new();
}

public sealed class HfModelEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("file")] public string File { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("sizeBytes")] public long? SizeBytes { get; set; }
    [JsonPropertyName("quant")] public string? Quant { get; set; }
    [JsonPropertyName("arch")] public string? Arch { get; set; }
    [JsonPropertyName("contextLength")] public int? ContextLength { get; set; }
    [JsonPropertyName("license")] public string? License { get; set; }
    [JsonPropertyName("multimodal")] public bool Multimodal { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
}

public sealed class HfCatalogFile
{
    [JsonPropertyName("models")] public List<HfModelEntry> Models { get; set; } = new();
}
