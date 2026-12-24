using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    public class ProviderCircuitBreakerTests {
        [Fact]
        public void IsAvailable_AfterFreshStart_ReturnsTrue() {
            var breaker = new ProviderCircuitBreaker();
            Assert.True(breaker.IsAvailable("provider"));
        }

        [Fact]
        public void RecordFailure_BelowThreshold_StaysAvailable() {
            var breaker = new ProviderCircuitBreaker();
            breaker.RecordFailure("provider");
            breaker.RecordFailure("provider");
            Assert.True(breaker.IsAvailable("provider"));
        }

        [Fact]
        public void RecordFailure_AtThreshold_OpensCircuit() {
            var breaker = new ProviderCircuitBreaker();
            for (var i = 0; i < 3; i++) { breaker.RecordFailure("provider"); }
            Assert.False(breaker.IsAvailable("provider"));
        }

        [Fact]
        public void RecordSuccess_ResetsFailureCount() {
            var breaker = new ProviderCircuitBreaker();
            breaker.RecordFailure("provider");
            breaker.RecordFailure("provider");
            breaker.RecordSuccess("provider");
            breaker.RecordFailure("provider");
            // two consecutive failures after the reset - still below the threshold of 3
            Assert.True(breaker.IsAvailable("provider"));
        }

        [Fact]
        public void RecordSuccess_AfterOpen_ClosesCircuit() {
            var breaker = new ProviderCircuitBreaker();
            for (var i = 0; i < 3; i++) { breaker.RecordFailure("provider"); }
            Assert.False(breaker.IsAvailable("provider"));

            // a probe success closes the circuit even though it was open
            breaker.RecordSuccess("provider");
            Assert.True(breaker.IsAvailable("provider"));
        }

        [Fact]
        public void Circuits_AreTrackedPerProvider() {
            var breaker = new ProviderCircuitBreaker();
            for (var i = 0; i < 3; i++) { breaker.RecordFailure("a"); }
            Assert.False(breaker.IsAvailable("a"));
            Assert.True(breaker.IsAvailable("b"));
        }
    }
}