using Jellyfin.Plugin.SendToKindle.Delivery;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class ServiceUserAccessTests
{
    [Fact]
    public void ServiceAccessRequiresAdministratorOrExplicitImmutableUserId()
    {
        Guid user = Guid.NewGuid();
        Assert.True(DeliveryRouter.ServiceUserAllowed(user, true, null));
        Assert.False(DeliveryRouter.ServiceUserAllowed(user, false, null));
        Assert.False(DeliveryRouter.ServiceUserAllowed(user, false, "reader, *"));
        Assert.False(DeliveryRouter.ServiceUserAllowed(user, false, Guid.NewGuid().ToString()));
        Assert.True(DeliveryRouter.ServiceUserAllowed(user, false, $" {user:N}, {Guid.NewGuid():D}"));
        Assert.False(DeliveryRouter.ServiceUserAllowed(user, false, ""));
    }
}
