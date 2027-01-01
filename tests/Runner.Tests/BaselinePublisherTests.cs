using Runner.Core;
using Runner.Services;
using Runner.Services.Compatibility;
using System.Security.Cryptography;

namespace Runner.Tests;

public sealed class BaselinePublisherTests
{
    [Fact]
    public void OnlyThePairedWorkerMayUseItsCurrentSignedAssignment()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string publisher = Protocol.Hash(key.ExportSubjectPublicKeyInfo());
        string nonce = Guid.NewGuid().ToString("N");
        var hash = new string('a', 64);
        var plan = new BootPlan(Protocol.Target, hash, new(hash, 10), new(new string('b', 64), 20), hash);
        var task = new Assignment(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
            Protocol.RunId(), 1, plan, Protocol.Digest(plan));
        var receipt = BaselinePublisher.Sign(key, task, nonce);
        var approval = Protocol.Decode<CatalogApproval>(Protocol.Encode(receipt));
        BaselinePublisher.Check(approval, publisher, task, nonce);
        Assert.Throws<InvalidDataException>(() => BaselinePublisher.Check(approval, publisher, task, "previous"));
        Assert.Throws<InvalidDataException>(() => BaselinePublisher.Check(approval, publisher, task with { Attempt = 2 }, nonce));
        Assert.Throws<InvalidDataException>(() => BaselinePublisher.Check(approval, publisher, task with { Node = "other" }, nonce));
        Assert.Throws<InvalidDataException>(() => BaselinePublisher.Check(approval, hash, task, nonce));
    }
}
