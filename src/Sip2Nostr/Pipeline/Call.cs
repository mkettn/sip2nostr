using SIPSorceryMedia.Abstractions;

namespace Sip2Nostr.Pipeline;

// A ringing call handed from SipCallSource to CallPipeline - see
// docs/pipeline.md for why answering is a stage's decision. Until
// a stage calls AnswerAsync the caller hears ringback and no audio flows,
// so a stage has to answer before using Audio. AnswerAsync answers at most
// once per call - every stage offered the call sees the same outcome - and
// returns false if the call can no longer be answered (the caller gave
// up, or the source couldn't answer it). AudioFormat is the codec Audio's
// RTP frames are encoded with.
public sealed record Call(
    string CallId,
    string CallerNumber,
    AudioFormat AudioFormat,
    ICallAudio Audio,
    Func<Task<bool>> AnswerAsync,
    Func<Task> HangupAsync,
    Task WhenRemoteHungUp);
