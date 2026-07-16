using AwesomeAssertions;
using ServiceLib.Manager;
using Xunit;

namespace ServiceLib.Tests.Manager;

public class PriorityFailoverConfigTests
{
    private static JsonObject CreateSource() => JsonNode.Parse(
        """
        {
          "outbounds": [
            {"tag":"route-p0000-a","protocol":"vless","settings":{}},
            {"tag":"route-p0000-c","protocol":"vless","settings":{}},
            {"tag":"route-p0005-b","protocol":"vless","settings":{}},
            {"tag":"chain-s0005","protocol":"loopback","settings":{"inboundTag":"chain-in-s0005"}}
          ],
          "routing": {
            "rules": [
              {"type":"field","inboundTag":["auto-proxy-in"],"balancerTag":"tier-s0000"},
              {"type":"field","inboundTag":["chain-in-s0005"],"balancerTag":"tier-s0005"}
            ],
            "balancers": [
              {"tag":"tier-s0000","selector":["route-p0000-a","route-p0000-c"],"fallbackTag":"chain-s0005","strategy":{"type":"leastLoad"}},
              {"tag":"tier-s0005","selector":["route-p0005-b"],"fallbackTag":"route-p0000-a","strategy":{"type":"leastLoad"}}
            ]
          },
          "burstObservatory": {
            "subjectSelector":["route-"],
            "pingConfig":{"destination":"https://www.gstatic.com/generate_204","interval":"20s"}
          }
        }
        """)!.AsObject();

    [Fact]
    public void Detect_ShouldPreservePrioritiesAndProbeUrl()
    {
        var plan = PriorityFailoverConfig.Detect(CreateSource());

        plan.Should().NotBeNull();
        plan!.Routes.Should().Equal("route-p0000-a", "route-p0000-c", "route-p0005-b");
        plan.Tiers.Select(tier => tier.Priority).Should().Equal(0, 5);
        plan.ProbeUrl.Should().Be("https://www.gstatic.com/generate_204");
    }

    [Fact]
    public void ChooseBestRoute_ShouldPreferPriorityBeforeLatency()
    {
        var plan = PriorityFailoverConfig.Detect(CreateSource())!;

        PriorityFailoverConfig.ChooseBestRoute(plan, new Dictionary<int, long>
        {
            [0] = 120,
            [1] = 45,
            [2] = 10,
        }).Should().Be(1);
    }

    [Fact]
    public void Activate_ShouldSelectOneRouteAndAddDedicatedProbeInbounds()
    {
        var source = CreateSource();
        var plan = PriorityFailoverConfig.Detect(source)!;

        var runtime = PriorityFailoverConfig.Activate(source, plan, 1, new Dictionary<string, int>
        {
            ["route-p0000-a"] = 21001,
            ["route-p0000-c"] = 21002,
            ["route-p0005-b"] = 21003,
        });

        runtime["burstObservatory"].Should().BeNull();
        var rootBalancer = runtime["routing"]!["balancers"]![0]!.AsObject();
        rootBalancer["selector"]!.AsArray().Select(item => item!.GetValue<string>())
            .Should().Equal("route-p0000-c");
        rootBalancer["fallbackTag"].Should().BeNull();
        runtime["inbounds"]!.AsArray().Should().HaveCount(3);
        runtime["routing"]!["rules"]![0]!["outboundTag"]!.GetValue<string>()
            .Should().Be("route-p0000-a");
    }

    [Fact]
    public void Detect_ShouldIgnoreOrdinaryConfigWithoutBurstObservatory()
    {
        var source = CreateSource();
        source.Remove("burstObservatory");

        PriorityFailoverConfig.Detect(source).Should().BeNull();
    }
}
