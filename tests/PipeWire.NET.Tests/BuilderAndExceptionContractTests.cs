using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The builder surfaces, asserted on directly, and the exception contract a caller branches on.
/// </summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class BuilderAndExceptionContractTests
{
    // - Stream properties -

    /// <summary>A stream says what it is, and what the application adds wins over it.</summary>
    [TestMethod]
    public void TheStreamProperties_SayWhatTheStreamIsUnlessTheApplicationDoes()
    {
        Dictionary<string, string> video = StreamProperties.For(
            SpaDirection.Input,
            StreamMediaType.Video,
            "my-name",
            PipeWireTarget.Any,
            extra: null
        );
        Assert.AreEqual("Video", video[PipeWireKeys.MediaType]);
        Assert.AreEqual("Capture", video[PipeWireKeys.MediaCategory]);
        Assert.AreEqual("my-name", video[PipeWireKeys.NodeName]);
        Assert.AreEqual("my-name", video[PipeWireKeys.NodeDescription]);
        Assert.IsFalse(video.ContainsKey(PipeWireKeys.TargetObject));

        // The byte length is what counts in a C string, and it is not the number of characters.
        string emoji = string.Concat(Enumerable.Repeat("\U0001F3B5", 200));
        Dictionary<string, string> audio = StreamProperties.For(
            SpaDirection.Output,
            StreamMediaType.Audio,
            "my-name",
            PipeWireTarget.Any,
            new Dictionary<string, string>
            {
                [PipeWireKeys.MediaRole] = "Production",
                [PipeWireKeys.NodeDescription] = emoji,
                ["custom.key"] = "custom value",
            }
        );
        Assert.AreEqual("Audio", audio[PipeWireKeys.MediaType]);
        Assert.AreEqual("Playback", audio[PipeWireKeys.MediaCategory]);
        Assert.AreEqual("Production", audio[PipeWireKeys.MediaRole]);
        Assert.AreEqual(emoji, audio[PipeWireKeys.NodeDescription]);
        Assert.AreEqual("custom value", audio["custom.key"]);
    }

    // - Exceptions -

    /// <summary>
    /// Every exception type carries the result, object and operation it was given.
    /// </summary>
    /// <remarks>
    /// These are what a caller branches on. <c>-13</c> is <c>EACCES</c>, a refusal it may be able to
    /// recover from; a transport errno is not. An exception that dropped its result would present
    /// every failure as the same unrecoverable one.
    /// </remarks>
    [TestMethod]
    public void EveryPipeWireException_CarriesItsResultObjectAndOperation()
    {
        const int Eacces = -13;
        const uint ExpectedId = 42;

        foreach (
            PipeWireException ex in new PipeWireException[]
            {
                new PipeWireConnectFailedException("connect", Eacces, ExpectedId, "denied"),
                new PipeWireConnectionClosedException("closed", Eacces, ExpectedId, "denied"),
                new PipeWireInteropException("interop", Eacces, ExpectedId, "denied"),
                new PipeWireRequestRefusedException("refused", Eacces, ExpectedId, "denied"),
            }
        )
        {
            string which = ex.GetType().Name;

            Assert.AreEqual(Eacces, ex.Result, $"{which} dropped its result");
            Assert.AreEqual(ExpectedId, ex.ObjectId, $"{which} dropped its object id");
            Assert.AreEqual("denied", ex.DaemonMessage, $"{which} dropped the daemon's message");
            Assert.IsTrue(ex.IsPermissionDenied, $"{which} did not classify EACCES as a refusal");
            Assert.IsFalse(ex.IsDisconnected, $"{which} classified EACCES as a disconnection");
        }
    }

    /// <summary>The classifiers separate a refusal from a disconnection from a stale object.</summary>
    /// <remarks>
    /// The three a caller acts on differently: retry, reconnect, or forget the object. Getting one
    /// wrong turns a recoverable refusal into a teardown or the reverse.
    /// </remarks>
    [TestMethod]
    public void TheErrnoClassifiers_SeparateTheCasesACallerActsOnDifferently()
    {
        const int Eacces = -13; // permission denied
        const int Enoent = -2; // no such object
        const int Epipe = -32; // the connection went away

        var refused = new PipeWireRequestRefusedException(
            "op",
            Eacces,
            objectId: null,
            daemonMessage: null
        );
        Assert.IsTrue(refused.IsPermissionDenied);
        Assert.IsFalse(refused.IsObjectGone);
        Assert.IsFalse(refused.IsDisconnected);

        var gone = new PipeWireRequestRefusedException(
            "op",
            Enoent,
            objectId: null,
            daemonMessage: null
        );
        Assert.IsTrue(gone.IsObjectGone);
        Assert.IsFalse(gone.IsPermissionDenied);

        var closed = new PipeWireConnectionClosedException(
            "op",
            Epipe,
            objectId: null,
            daemonMessage: null
        );
        Assert.IsTrue(closed.IsDisconnected);
        Assert.IsFalse(closed.IsPermissionDenied);
    }

    /// <summary>The parameterless and message-only constructors do not throw or lose the message.</summary>
    /// <remarks>
    /// They exist because the exception design guidelines ask for them. Nothing constructed them,
    /// so nothing would have noticed one throwing on a null result it did not expect.
    /// </remarks>
    [TestMethod]
    public void TheConventionalConstructors_Work()
    {
        Assert.AreEqual("boom", new PipeWireInteropException("boom").Message);

        var inner = new InvalidOperationException("inner");
        var wrapped = new PipeWireConnectFailedException("outer", inner);
        Assert.AreSame(inner, wrapped.InnerException);

        // A default-constructed one has no result to report, and must not pretend otherwise.
        Assert.IsFalse(new PipeWireRequestRefusedException().IsPermissionDenied);
    }
}
