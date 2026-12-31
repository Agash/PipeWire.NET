using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class GraphStoreTests : PipeWireTestBase
{
    [TestMethod]
    public void Remove_ANode_TakesItsPortsAndTheirLinksWithIt()
    {
        GraphStore store = TwoLinkedNodes();

        IReadOnlyList<PipeWireObject> removed = store.Remove(1);

        Assert.AreSequenceEqual(
            new uint[] { 100, 10, 1 },
            [.. removed.Select(o => o.Id)],
            "links leave first, then ports, then the node"
        );
        Assert.AreSequenceEqual(
            new uint[] { 2, 20 },
            [.. store.Current.Objects.Select(o => o.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
        Assert.IsEmpty(store.Remove(10), "the port's own removal finds nothing left");
    }

    [TestMethod]
    public void TryAdd_APortOfARemovedNode_IsRefusedUntilANodeTakesTheId()
    {
        GraphStore store = TwoLinkedNodes();
        store.Remove(1);

        Assert.IsFalse(store.TryAdd(Announced.Port(11, 1, SpaDirection.Output)));
        Assert.IsTrue(store.TryAdd(Announced.Node(1)));
        Assert.IsTrue(store.TryAdd(Announced.Port(11, 1, SpaDirection.Output)));
    }

    [TestMethod]
    public void Current_WithoutAChange_IsTheSameSnapshot()
    {
        GraphStore store = TwoLinkedNodes();
        PipeWireGraphSnapshot before = store.Current;

        Assert.IsFalse(store.Update(1, held => held), "nothing changed");
        Assert.AreSame(before, store.Current);

        Assert.IsTrue(store.Update(1, held => held.WithProperties(PipeWireProperties.Empty)));
        Assert.AreEqual(before.Version + 1, store.Current.Version);
        Assert.IsNotNull(before.GetNode(1), "a snapshot somebody holds never changes");
    }

    [TestMethod]
    public void Update_APortWithoutItsNode_ThrowsAndKeepsThePort()
    {
        GraphStore store = TwoLinkedNodes();
        PipeWireObject? port = store.Find(10);

        Assert.ThrowsExactly<FormatException>(() =>
            store.Update(10, held => held.WithProperties(PipeWireProperties.Empty))
        );
        Assert.AreSame(port, store.Find(10));
    }

    private static GraphStore TwoLinkedNodes()
    {
        var store = new GraphStore();
        store.TryAdd(Announced.Node(1));
        store.TryAdd(Announced.Node(2));
        store.TryAdd(Announced.Port(10, 1, SpaDirection.Output));
        store.TryAdd(Announced.Port(20, 2, SpaDirection.Input));
        store.TryAdd(Announced.Link(100, 1, 10, 2, 20));
        return store;
    }
}
