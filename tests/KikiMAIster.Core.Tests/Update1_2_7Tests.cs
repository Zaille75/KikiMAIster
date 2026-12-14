using KikiMAIster.Core;
using Xunit;

namespace KikiMAIster.Core.Tests;

/// 1.2.7: Zaille75's reports of 2026-11-22 sent on 2026-12-14 (Antipathie in Maître des malus, Catastrophe, Orchestre).
public class Update1_2_7Tests : TestBase
{
    [Fact]
    public void Antipathie_CountsOneStackPerApplication()
    {
        Power(A, Enemy, "DISLIKE_YOU_POWER", 75);
        Power(A, Enemy, "DISLIKE_YOU_POWER", 50);
        Power(A, Enemy, "VULNERABLE_POWER", 2);
        var applied = Combat(IdA).DebuffsApplied;
        Assert.Equal(2, applied["DISLIKE_YOU_POWER"].Stacks);
        Assert.Equal(2, applied["DISLIKE_YOU_POWER"].Count);
        Assert.Equal(4, Trophies.All.First(c => c.Key == "trophy.debuffs").Value(Combat(IdA)));
    }

    [Fact]
    public void DebuffRecords_ClearedOnlySinceTheFool()
    {
        var names = new Dictionary<ulong, string> { [1] = "Kiki" };
        var old = new RecordBook();
        old.Add(new Dictionary<ulong, PlayerStats> { [1] = WithDebuffs(40) }, names, victory: true, "2026-11-01");
        old.Clear("trophy.debuffs", e => string.CompareOrdinal(e.Date, "2026-11-12") >= 0);
        Assert.Equal(40, old.Best("trophy.debuffs")!.Value);

        var fool = new RecordBook();
        fool.Add(new Dictionary<ulong, PlayerStats> { [1] = WithDebuffs(1146) }, names, victory: true, "2026-11-22");
        fool.Clear("trophy.debuffs", e => string.CompareOrdinal(e.Date, "2026-11-12") >= 0);
        Assert.Null(fool.Best("trophy.debuffs"));
        Assert.NotNull(fool.Best("trophy.damage"));
    }

    private static PlayerStats WithDebuffs(double stacks)
    {
        var s = new PlayerStats { DamageDealt = 10 };
        s.DebuffsApplied["VULNERABLE_POWER"] = new PowerTally { Count = 1, Stacks = stacks };
        return s;
    }
}
