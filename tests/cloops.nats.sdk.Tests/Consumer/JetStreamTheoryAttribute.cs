using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

/// <summary>A theory that needs the same server as <see cref="JetStreamFactAttribute"/>.</summary>
public sealed class JetStreamTheoryAttribute : TheoryAttribute
{
    public JetStreamTheoryAttribute() => Skip = new JetStreamFactAttribute().Skip;
}
