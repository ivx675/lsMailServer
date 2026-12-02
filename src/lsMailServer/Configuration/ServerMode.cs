using System.Text.Json.Serialization;

namespace lsMailServer.Configuration
{
    /// <summary>
    /// Defines the operational role of the mail server instance.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ServerMode
    {
        /// <summary>All-in-one mail server supporting local mailboxes, inbound delivery, and authenticated outbound relay.</summary>
        FullServer = 0,

        /// <summary>Internal/private mail server supporting local mailboxes only, blocking external outbound relay.</summary>
        LocalOnly = 1,

        /// <summary>Authenticated SMTP submission and outbound relay server with no local mailbox delivery.</summary>
        AuthenticatedRelayOnly = 2,

        /// <summary>Edge MX gateway that verifies recipients live against a Smart Host and relays domain mail downstream.</summary>
        Gateway = 3
    }
}