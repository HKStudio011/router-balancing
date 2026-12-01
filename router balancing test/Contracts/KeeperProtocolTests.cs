using Google.Protobuf;
using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;

namespace router_balancing_test.Contracts;

/// <summary>Kiểm tra compatibility, validation và authorization của Keeper protocol v1.</summary>
public sealed class KeeperProtocolTests
{
    [Fact]
    public void Negotiate_ExactMajorAndCapabilities_ReturnsMinorIntersection()
    {
        var result = ProtocolNegotiator.Negotiate(clientMajor: 1, clientMinor: 3,
            serverMajor: 1, serverMinor: 2,
            requiredCapabilities: ["execute", "hold"], supportedCapabilities: ["execute", "hold", "seal"]);

        Assert.True(result.Compatible);
        Assert.Equal(2U, result.Minor);
        Assert.Equal(["execute", "hold"], result.Capabilities);
    }

    [Theory]
    [InlineData(2, "major")]
    [InlineData(1, "capability")]
    public void Negotiate_MajorMismatchOrMissingCapability_Fails(uint major, string reason)
    {
        var required = reason == "capability" ? new[] { "activate" } : new[] { "execute" };
        var result = ProtocolNegotiator.Negotiate(major, 0, 1, 0,
            required, ["execute", "hold"]);

        Assert.False(result.Compatible);
        Assert.Contains(reason, result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateEnvelope_RequiredIdentityAndEnums_MustBePresent()
    {
        var valid = ValidEnvelope();
        RequestEnvelopeValidator.Validate(valid);

        valid.Endpoint = ProxyEndpoint.Unspecified;
        var error = Assert.Throws<RpcException>(() => RequestEnvelopeValidator.Validate(valid));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public void ValidateEnvelope_BodyAtLimitAllowed_AboveLimitRejected()
    {
        var valid = ValidEnvelope();
        valid.Body = ByteString.CopyFrom(new byte[RequestEnvelopeValidator.MaxBodyBytes]);
        RequestEnvelopeValidator.Validate(valid);

        valid.Body = ByteString.CopyFrom(new byte[RequestEnvelopeValidator.MaxBodyBytes + 1]);
        var error = Assert.Throws<RpcException>(() => RequestEnvelopeValidator.Validate(valid));
        Assert.Equal(StatusCode.ResourceExhausted, error.StatusCode);
    }

    [Fact]
    public void Authorize_MissingWrongOrGenerationMismatchCapability_IsRejected()
    {
        var missing = Assert.Throws<RpcException>(() =>
            CapabilityAuthorization.Authorize("expected", null, "generation", "generation"));
        Assert.Equal(StatusCode.Unauthenticated, missing.StatusCode);

        var wrong = Assert.Throws<RpcException>(() =>
            CapabilityAuthorization.Authorize("expected", "wrong", "generation", "generation"));
        Assert.Equal(StatusCode.Unauthenticated, wrong.StatusCode);
        Assert.DoesNotContain("expected", wrong.Message);
        Assert.DoesNotContain("wrong", wrong.Message);

        var stale = Assert.Throws<RpcException>(() =>
            CapabilityAuthorization.Authorize("expected", "expected", "generation", "stale"));
        Assert.Equal(StatusCode.PermissionDenied, stale.StatusCode);
    }

    private static RequestEnvelope ValidEnvelope() => new()
    {
        ProtocolMajor = 1,
        RequestId = "req-1",
        GenerationId = Guid.NewGuid().ToString(),
        OwnershipRevision = 0,
        InternalAttempt = 1,
        Endpoint = ProxyEndpoint.Chat,
        Priority = RequestPriority.Normal,
        AdmissionOrder = 1,
        Body = ByteString.CopyFromUtf8("body"),
        EverDispatched = false,
    };
}
