using System.Text.Json.Nodes;

namespace DesktopNMS.Core.Intelligence;

public sealed class SavedIntelligenceChat
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "New chat";
    public bool IsRenamed { get; set; }
    public bool IsPinned { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? Model { get; set; }

    /// <summary>
    /// Which provider owns the conversation (#97): an
    /// <see cref="Configuration.AppSettings.IntelligenceProvider"/> id, or null for a chat saved
    /// before providers existed, which is ChatGPT's. A chat moves to another provider only when the user says so.
    /// </summary>
    public string? Provider { get; set; }

    /// <summary>The reasoning level the chat asks with, or null for the model's default.</summary>
    public string? Effort { get; set; }

    /// <summary>
    /// The agent provider's own session or thread to continue, as that agent
    /// named it. Provider-internal: it isn't exported, and it's dropped when the
    /// chat moves to another provider.
    /// </summary>
    public string? ProviderSession { get; set; }

    /// <summary>The chat's detail level (<see cref="IntelligenceDetail"/>); older chats hold a reply style, which Normalize maps.</summary>
    public string? ReplyStyle { get; set; }
    public DashyOutfit Outfit { get; set; }
    public string Draft { get; set; } = string.Empty;
    public JsonArray History { get; set; } = new();
    public List<SavedIntelligenceMessage> Messages { get; set; } = new();
    public List<SavedChatSpotlight> Spotlight { get; set; } = new();
    public List<string> LookedAt { get; set; } = new();

    /// <summary>What's attached to the question being written, kept with <see cref="Draft"/>.</summary>
    public List<IntelligenceAttachment> Attachments { get; set; } = new();
}

public sealed class SavedIntelligenceMessage
{
    public bool IsUser { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? Activity { get; set; }

    /// <summary>The detail level the answer was asked for, as <see cref="SavedIntelligenceChat.ReplyStyle"/>.</summary>
    public string? ReplyStyle { get; set; }
    public List<IntelligenceStatusCard> StatusCards { get; set; } = new();
    public List<IntelligenceInlineReference> PriorReferences { get; set; } = new();
    public List<IntelligenceToolObservation> ToolObservations { get; set; } = new();
    public bool IsIncomplete { get; set; }
    public IntelligenceReplyOutcome? Outcome { get; set; }
    public string? SubmittedQuestion { get; set; }
    public string? FailureText { get; set; }
    public List<IntelligenceImage> Images { get; set; } = new();

    /// <summary>
    /// Set when this entry marks the chat moving to another provider rather
    /// than a question or an answer: the transcript shows it as a divider, so
    /// a reader can tell which provider answered what.
    /// </summary>
    public IntelligenceHandoff? Handoff { get; set; }

    /// <summary>What a question was asked about, beyond its text; empty for an answer.</summary>
    public List<IntelligenceAttachment> Attachments { get; set; } = new();
}

/// <summary>
/// A chat changing hands: the provider ids (see
/// <see cref="Configuration.AppSettings.IntelligenceProvider"/>) and the model
/// names as the picker showed them, from and to.
/// </summary>
public sealed record IntelligenceHandoff(string FromProvider, string FromModel, string ToProvider, string ToModel);

public sealed record SavedChatSpotlight(int Kind, int Id, string Name)
{
    public IntelligenceObjectReference? Object { get; init; }
}
public enum IntelligenceReplyOutcome { Generating, Completed, Stopped, Interrupted, Failed }
/// <param name="Unreadable">File names of saved chats that couldn't be read this time; damaged ones are renamed to <c>.chat.bad</c>.</param>
public sealed record SavedChatCollection(Guid? ActiveId, IReadOnlyList<SavedIntelligenceChat> Chats, IReadOnlyList<string>? Unreadable = null);

public interface IIntelligenceChatStore
{
    SavedChatCollection Load(string scope);
    void Save(string scope, SavedIntelligenceChat chat, bool makeActive = true);
    void Delete(string scope, Guid id);
}
