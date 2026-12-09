using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using Grpc.Core;

namespace EagleEyes.Service;

/// <summary>
/// The one server-side check of the contract version field. Every rpc calls it before doing anything
/// else; see "Every request carries" in backend/EagleEyes.Contracts/Protos/README.md.
/// </summary>
public static class SchemaVersionGate
{
    // Wire name taken from the generated descriptor so the message follows the contract.
    private static readonly string Field =
        ListCamerasRequest.Descriptor.FindFieldByNumber(ListCamerasRequest.SchemaVersionFieldNumber).Name;

    /// <summary>Throws FAILED_PRECONDITION naming the received and the supported versions unless the version is supported.</summary>
    /// <param name="version">The version field of the request.</param>
    /// <exception cref="RpcException">The version is not supported (0 means unset).</exception>
    public static void Require(uint version)
    {
        if (EventSchema.IsSupported(version))
        {
            return;
        }

        throw new RpcException(new Status(
            StatusCode.FailedPrecondition,
            $"{Field} {version} is not supported; this server streams {Field} " +
            $"{string.Join(", ", EventSchema.SupportedVersions.Order())}."));
    }
}
