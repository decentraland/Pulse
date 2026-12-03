using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Pulse.Peers;

namespace DCLPulseTests;

[TestFixture]
public class SceneListenerOptionsTests
{
    private const string WALLET = "0xaBc00000000000000000000000000000000000aA";

    [TestCase(null, null, null, "missing or blank")]
    [TestCase("", WALLET, null, "missing or blank")]
    [TestCase("  ", WALLET, null, "missing or blank")]
    [TestCase("mistyped-setting", WALLET, null, "malformed")]
    [TestCase("0xabc000000000000000000000000000000000000g", null, null, "malformed")]
    [TestCase("abc0000000000000000000000000000000000001", null, null, "malformed")]
    [TestCase(null, WALLET, WALLET, null)]
    [TestCase("  " + WALLET + "  ", "ignored-section-value", WALLET, null)]
    public void ReadStartupWallet(string? flat, string? section, string? expectedWallet, string? warningReason)
    {
        var config = new ConfigurationManager();
        config["AUTHORITATIVE_SERVER_ADDRESS"] = flat;
        config["SceneListener:AuthoritativeServerAddress"] = section;
        var logger = Substitute.For<ILogger>();

        string? actual = SceneListenerOptions.ReadAuthoritativeServerAddress(config, logger);
        var warnings = logger.ReceivedCalls().Select(call => call.GetArguments())
            .Where(args => args.Length >= 3 && args[0] is LogLevel.Warning)
            .Select(args => args[2]!.ToString()).ToArray();

        Assert.That(actual, Is.EqualTo(expectedWallet));
        if (warningReason == null)
            Assert.That(warnings, Is.Empty);
        else
        {
            Assert.That(warnings, Has.Length.EqualTo(1));
            Assert.That(warnings[0], Does.Contain("AUTHORITATIVE_SERVER_ADDRESS").And.Contain(warningReason));
            if (!string.IsNullOrWhiteSpace(flat))
                Assert.That(warnings[0], Does.Not.Contain(flat));
        }
    }
}
