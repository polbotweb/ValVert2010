using NUnit.Framework;

namespace ValVert.Tests.EditMode
{
    /// <summary>Ports of valvert3's tests/telemetry.test.ts and tests/quality-controller.test.ts.</summary>
    public class PerfTelemetryTests
    {
        static ValVertFrameTelemetry.Stats P95(float ms) => new ValVertFrameTelemetry.Stats { sampleCount = 100, meanMs = 12, p95Ms = ms };

        [Test] public void Telemetry_EmptyWindow_IsZero()
        {
            var s = new ValVertFrameTelemetry().Snapshot();
            Assert.AreEqual(0, s.sampleCount); Assert.AreEqual(0f, s.meanMs); Assert.AreEqual(0f, s.p95Ms);
        }

        [Test] public void Telemetry_MeanAndP95_UseCeilRank()
        {
            var t = new ValVertFrameTelemetry(100);
            for (int i = 1; i <= 100; i++) t.Push(i);
            var s = t.Snapshot();
            Assert.AreEqual(50.5f, s.meanMs, 1e-4f); Assert.AreEqual(95f, s.p95Ms);
            var one = new ValVertFrameTelemetry(); one.Push(7f);
            Assert.AreEqual(7f, one.Snapshot().p95Ms);
        }

        [Test] public void Telemetry_SlidingWindow_AndInvalidSamplesIgnored()
        {
            var t = new ValVertFrameTelemetry(3);
            t.Push(100); t.Push(1); t.Push(2); t.Push(3); t.Push(-1); t.Push(float.NaN); t.Push(float.PositiveInfinity);
            var s = t.Snapshot(new ValVertFrameTelemetry.Counters { drawCalls = 5, triangles = 9, pendingTiles = 2 });
            Assert.AreEqual(3, s.sampleCount); Assert.AreEqual(2f, s.meanMs, 1e-5f); Assert.AreEqual(3f, s.p95Ms);
            Assert.AreEqual(5, s.counters.drawCalls); Assert.AreEqual(2, s.counters.pendingTiles);
            Assert.AreEqual(500f, s.Fps, 1e-3f);
            Assert.Throws<System.ArgumentOutOfRangeException>(() => new ValVertFrameTelemetry(0));
        }

        [Test] public void Quality_LowersResolutionFirst()
        {
            var st = ValVertQualityController.Initial();
            for (int i = 0; i < 3; i++) st = ValVertQualityController.Next(P95(20), st);
            Assert.AreEqual(1, st.tier);
            var T = ValVertQualityController.Tiers;
            Assert.Less(T[1].renderScale, T[0].renderScale); Assert.AreEqual(T[0].distanceScale, T[1].distanceScale);
        }

        [Test] public void Quality_ThenDistances()
        {
            var st = ValVertQualityController.Initial();
            for (int i = 0; i < 6; i++) st = ValVertQualityController.Next(P95(20), st);
            Assert.AreEqual(2, st.tier);
            var T = ValVertQualityController.Tiers;
            Assert.AreEqual(T[1].renderScale, T[2].renderScale); Assert.Less(T[2].distanceScale, T[1].distanceScale);
        }

        [Test] public void Quality_OneSlowEvaluationDoesNothing_RecoversAfterThreeGoodOnes_ClampsAtLastTier()
        {
            Assert.AreEqual(0, ValVertQualityController.Next(P95(20), ValVertQualityController.Initial()).tier);
            var st = ValVertQualityController.Initial();
            for (int i = 0; i < 3; i++) st = ValVertQualityController.Next(P95(20), st);
            for (int i = 0; i < 3; i++) st = ValVertQualityController.Next(P95(12), st);
            Assert.AreEqual(0, st.tier);
            for (int i = 0; i < 100; i++) st = ValVertQualityController.Next(P95(40), st);
            Assert.AreEqual(ValVertQualityController.Tiers.Length - 1, st.tier);
            var mid = ValVertQualityController.Next(P95(15), st);         // between recover and budget: counters reset only
            Assert.AreEqual(st.tier, mid.tier); Assert.AreEqual(0, mid.aboveBudget + mid.belowBudget);
        }

        [Test] public void Quality_ManualOverridesController()
        {
            var m = ValVertQualityController.SetManual(ValVertQualityController.Initial(), 3);
            Assert.AreEqual(ValVertQualityController.Mode.Manual, m.mode);
            Assert.AreEqual(3, ValVertQualityController.Next(P95(30), m).tier);
            Assert.AreEqual(ValVertQualityController.Tiers.Length - 1, ValVertQualityController.SetManual(m, 99).tier);
            Assert.AreEqual(ValVertQualityController.Mode.Auto, ValVertQualityController.SetAuto(m).mode);
        }
    }
}
