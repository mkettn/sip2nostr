using SIPSorceryMedia.Abstractions;

namespace Sip2Nostr.Pipeline;

public sealed record Call(
    string CallId,
    string CallerNumber,
    AudioFormat AudioFormat,
    ICallAudio Audio,
    Func<Task<bool>> AnswerAsync,
    Func<Task> HangupAsync,
    Task WhenRemoteHungUp);
