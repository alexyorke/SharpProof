namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class ArgumentNullGuardBoundaryTests
{
    [Test]
    public void BackendGuardsPreserveParameterNames()
    {
        var optionsError = Assert.Throws<ArgumentNullException>(
            (Action)(
                () =>
                {
                    _ = new CallableSolverSession(new IrFactory(), null!);
                }
            )
        );

        using var backend = new CallableSolverSession(new IrFactory(), new IrSmtBackendOptions());

        var queryError = Assert.Throws<ArgumentNullException>(
            (Action)(
                () =>
                {
                    _ = backend.CheckAsync(null!, TestContext.CurrentContext.CancellationToken);
                }
            )
        );

        Assert.That(optionsError!.ParamName, Is.EqualTo("options"));
        Assert.That(queryError!.ParamName, Is.EqualTo("query"));
    }
}
