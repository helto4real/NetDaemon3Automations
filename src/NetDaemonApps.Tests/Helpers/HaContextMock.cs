using System.Reactive.Subjects;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NSubstitute;

namespace NetDaemonApps.Tests.Helpers;

public class HaContextMock
{
    public HaContextMock()
    {
        HaContext = Substitute.For<IHaContext>();
        // StateChanges() is an extension over StateAllChanges(), so only the latter is stubbed;
        // stubbing StateChanges() would silently replace StateAllChanges() with a filtered stream.
        HaContext.StateAllChanges().Returns(StateChangeSubject);
    }

    public IHaContext HaContext { get; init; }
    public Subject<StateChange> StateChangeSubject { get; } = new();
}
