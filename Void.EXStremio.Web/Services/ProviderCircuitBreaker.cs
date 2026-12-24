using System.Collections.Concurrent;

namespace Void.EXStremio.Web.Services {
    // Per-provider circuit breaker. After `FailureThreshold` consecutive failures a provider is
    // marked open and skipped for `Cooldown`, so one flaky cdn (or a dead kinopoisk lookup) doesn't
    // stall or slow every subsequent stream request. Once the cooldown elapses the next call acts as
    // a probe: a success closes the circuit, another failure reopens it for another cooldown.
    public class ProviderCircuitBreaker {
        const int FailureThreshold = 3;
        static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);

        readonly ConcurrentDictionary<string, State> states = new();

        class State {
            public int ConsecutiveFailures;
            // default(DateTime) = closed; otherwise the instant the open state expires
            public DateTime OpenedUntil;
        }

        public bool IsAvailable(string providerName) {
            var state = states.GetOrAdd(providerName, _ => new State());
            lock (state) {
                return state.OpenedUntil == default || DateTime.UtcNow >= state.OpenedUntil;
            }
        }

        public void RecordSuccess(string providerName) {
            var state = states.GetOrAdd(providerName, _ => new State());
            lock (state) {
                state.ConsecutiveFailures = 0;
                state.OpenedUntil = default;
            }
        }

        public void RecordFailure(string providerName) {
            var state = states.GetOrAdd(providerName, _ => new State());
            lock (state) {
                state.ConsecutiveFailures++;
                if (state.ConsecutiveFailures >= FailureThreshold) {
                    state.OpenedUntil = DateTime.UtcNow + Cooldown;
                }
            }
        }
    }
}