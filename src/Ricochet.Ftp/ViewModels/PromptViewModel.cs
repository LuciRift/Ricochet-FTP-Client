using System.Collections.ObjectModel;
using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Transfers;
using Ricochet.Ftp.Design;

namespace Ricochet.Ftp.ViewModels;

/// <summary>One button on the prompt sheet.</summary>
public sealed class PromptButton(string label, string result, string kind, PromptViewModel owner)
{
    public string Label { get; } = label;

    public string Result { get; } = result;

    /// <summary>"primary", "secondary", "danger" or "ghost".</summary>
    public string Kind { get; } = kind;

    public Command Choose { get; } = new(() => owner.Answer(result));
}

public sealed record PromptRequest(
    string Eyebrow,
    string Title,
    string Message,
    IReadOnlyList<(string Label, string Result, string Kind)> Buttons,
    string Tone = "accent",
    string? Detail = null,
    string? CheckLabel = null,
    string? Input = null,
    string? InputPlaceholder = null);

public sealed record PromptAnswer(string Result, bool Checked, string Input);

/// <summary>
/// The sheet that slides over the window when the app needs a decision:
/// delete this, overwrite that, trust this server, name this folder.
/// </summary>
/// <remarks>
/// <para>
/// The support console never used dialogs. This keeps to that look: it is a
/// SheetPanel over a dim scrim inside the window, not a ContentDialog.
/// </para>
/// <para>
/// Requests can come from any thread (a host key prompt arrives from inside
/// an SSH handshake on a pool thread) and are shown one at a time in order.
/// </para>
/// </remarks>
public sealed class PromptViewModel : Observable, IHostTrustPrompt
{
    private readonly Action<Action> _ui;
    private readonly SemaphoreSlim _one = new(1, 1);
    private TaskCompletionSource<PromptAnswer>? _pending;
    private bool _isOpen;
    private bool _checked;
    private string _input = string.Empty;
    private PromptRequest _request = new(string.Empty, string.Empty, string.Empty, []);

    public PromptViewModel(Action<Action> ui)
    {
        _ui = ui;
    }

    public bool IsOpen
    {
        get => _isOpen;
        private set => Set(ref _isOpen, value);
    }

    public string Eyebrow => _request.Eyebrow;

    public string Title => _request.Title;

    public string Message => _request.Message;

    public string Detail => _request.Detail ?? string.Empty;

    public bool HasDetail => !string.IsNullOrEmpty(_request.Detail);

    public string Tone => _request.Tone;

    public string Glyph => _request.Tone switch
    {
        "bad" => Glyphs.Code(0xEA39),
        "warn" => Glyphs.Code(0xE7BA),
        _ => Glyphs.Code(0xE946),
    };

    public string CheckLabel => _request.CheckLabel ?? string.Empty;

    public bool HasCheck => _request.CheckLabel is not null;

    public bool Checked
    {
        get => _checked;
        set => Set(ref _checked, value);
    }

    public bool HasInput => _request.Input is not null;

    public string InputPlaceholder => _request.InputPlaceholder ?? string.Empty;

    public string Input
    {
        get => _input;
        set => Set(ref _input, value);
    }

    public ObservableCollection<PromptButton> Buttons { get; } = [];

    /// <summary>Shows a request and waits for the answer. Safe from any thread.</summary>
    public async Task<PromptAnswer> ShowAsync(PromptRequest request)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            var done = new TaskCompletionSource<PromptAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ui(() =>
            {
                _pending = done;
                _request = request;
                Checked = false;
                Input = request.Input ?? string.Empty;
                Buttons.Clear();
                foreach (var (label, result, kind) in request.Buttons) Buttons.Add(new PromptButton(label, result, kind, this));
                Raise(string.Empty);
                IsOpen = true;
            });
            return await done.Task.ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The Escape key: always the safe way out, never "trust" or
    /// "delete", whatever order the buttons are in.</summary>
    public void Dismiss()
    {
        if (!IsOpen) return;
        var safe = Buttons.FirstOrDefault(b => b.Result is "no" or "cancel" or nameof(ConflictPolicy.Skip));
        Answer(safe?.Result ?? "cancel");
    }

    /// <summary>Enter in the input box presses the first button.</summary>
    public void AcceptDefault()
    {
        if (!IsOpen) return;
        Answer(Buttons.FirstOrDefault()?.Result ?? "ok");
    }

    internal void Answer(string result)
    {
        var pending = _pending;
        _pending = null;
        IsOpen = false;
        pending?.TrySetResult(new PromptAnswer(result, Checked, Input.Trim()));
    }

    public async Task<bool> ConfirmAsync(string eyebrow, string title, string message, string confirm, bool danger = false, string? detail = null)
    {
        var answer = await ShowAsync(new PromptRequest(
            eyebrow, title, message,
            ((string Label, string Result, string Kind)[])[(confirm, "yes", danger ? "danger" : "primary"), ("Cancel", "no", "ghost")],
            danger ? "bad" : "accent",
            detail)).ConfigureAwait(false);
        return answer.Result == "yes";
    }

    /// <summary>Asks for a name; null when cancelled or left empty.</summary>
    public async Task<string?> AskTextAsync(string eyebrow, string title, string message, string action, string initial, string placeholder)
    {
        var answer = await ShowAsync(new PromptRequest(
            eyebrow, title, message,
            ((string Label, string Result, string Kind)[])[(action, "ok", "primary"), ("Cancel", "cancel", "ghost")],
            Input: initial,
            InputPlaceholder: placeholder)).ConfigureAwait(false);
        return answer.Result == "ok" && answer.Input.Length > 0 ? answer.Input : null;
    }

    /// <summary>The transfer queue's question when a destination file exists.</summary>
    public async Task<ConflictAnswer> AskConflictAsync(ConflictQuestion question)
    {
        var buttons = new List<(string, string, string)> { ("Overwrite", nameof(ConflictPolicy.Overwrite), "primary") };
        if (question.CanResume) buttons.Add(("Resume", nameof(ConflictPolicy.Resume), "secondary"));
        buttons.Add(("Keep both", nameof(ConflictPolicy.Rename), "secondary"));
        buttons.Add(("Skip", nameof(ConflictPolicy.Skip), "ghost"));

        var detail = $"There now   {Humanise.Bytes(question.ExistingSize),10}   {Humanise.Modified(question.ExistingModified)}\n"
            + $"Incoming    {Humanise.Bytes(question.IncomingSize),10}   {Humanise.Modified(question.IncomingModified)}";
        var answer = await ShowAsync(new PromptRequest(
            question.Item.Direction == TransferDirection.Upload ? "UPLOAD" : "DOWNLOAD",
            $"{question.Item.Name} already exists",
            $"There's already a file at {question.Destination}. What should happen to it?",
            buttons,
            "warn",
            detail,
            CheckLabel: "Do this for every conflict in this batch")).ConfigureAwait(false);

        var choice = Enum.TryParse<ConflictPolicy>(answer.Result, out var parsed) ? parsed : ConflictPolicy.Skip;
        return new ConflictAnswer(choice, answer.Checked);
    }

    async Task<bool> IHostTrustPrompt.ConfirmAsync(HostKeyChallenge challenge)
    {
        var what = challenge.Kind == HostKeyKind.Ssh ? "host key" : "certificate";
        PromptRequest request;
        if (challenge.IsChanged)
        {
            request = new PromptRequest(
                "SECURITY WARNING",
                $"{challenge.Endpoint} has a different {what}",
                $"This server's {what} isn't the one you trusted before. That happens when a server is reinstalled, "
                + "but it is also exactly what an attacker in the middle of your connection looks like. "
                + "Only continue if you know why it changed.",
                ((string Label, string Result, string Kind)[])[("Don't connect", "no", "primary"), ("Trust the new one", "yes", "danger")],
                "bad",
                $"Before  {challenge.Previous}\nNow     {challenge.Fingerprint}\n{challenge.Detail}");
        }
        else
        {
            request = new PromptRequest(
                "NEW SERVER",
                $"Trust {challenge.Endpoint}?",
                challenge.Kind == HostKeyKind.Ssh
                    ? "This is the first time you've connected to this server. Check its fingerprint with whoever runs it, then trust it. You won't be asked again unless it changes."
                    : "Windows doesn't trust this server's certificate, which is normal for self-signed ones. Check the fingerprint, then trust it. You won't be asked again unless it changes.",
                ((string Label, string Result, string Kind)[])[("Trust and connect", "yes", "primary"), ("Cancel", "no", "ghost")],
                "warn",
                $"{challenge.Algorithm}  {challenge.Fingerprint}\n{challenge.Detail}");
        }
        var answer = await ShowAsync(request).ConfigureAwait(false);
        return answer.Result == "yes";
    }
}
