using Azure.Messaging.ServiceBus;
using QueueJanne.Core.Entities;
using QueueJanne.Core.ServiceBus;

namespace QueueJanne.Core.Tests;

public class SubscriptionMappingTests
{
    private static readonly SubscriptionDefinition Empty = new("billing", "test")
    {
        ForwardTo = null,
        ForwardDeadLetteredMessagesTo = null,
        UserMetadata = null,
    };

    [Fact]
    public void A_subscription_without_optional_settings_can_be_created()
    {
        var options = ServiceBusNamespaceClient.ToSdk(Empty);

        Assert.Equal(string.Empty, options.UserMetadata);
        Assert.Null(options.ForwardTo);
    }

    [Fact]
    public void Clearing_optional_settings_of_an_existing_subscription_is_accepted()
    {
        var current = ServiceBusModelFactory.SubscriptionProperties(
            "billing",
            "test",
            lockDuration: TimeSpan.FromMinutes(1),
            defaultMessageTimeToLive: TimeSpan.MaxValue,
            autoDeleteOnIdle: TimeSpan.MaxValue,
            maxDeliveryCount: 10,
            userMetadata: "old notes",
            forwardTo: "sb://ns.servicebus.windows.net/archive");

        ServiceBusNamespaceClient.Apply(Empty, current);

        Assert.Equal(string.Empty, current.UserMetadata);
        Assert.Null(current.ForwardTo);
    }
}
