using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Unit {
    public class MediaNameSimilarityTests {
        [Fact]
        public void Calculate_IdenticalNames_Returns100() {
            Assert.Equal(100f, MediaNameSimilarity.Calculate("Inception", "Inception"));
        }

        [Fact]
        public void Calculate_CaseInsensitive() {
            // sanitization uppercases both sides, so case alone doesn't reduce the score
            Assert.Equal(100f, MediaNameSimilarity.Calculate("inception", "INCEPTION"));
        }

        [Fact]
        public void Calculate_IgnoresPunctuationAndDigits() {
            // "Inception (2010)" sanitizes to "INCEPTION2010"
            Assert.Equal(100f, MediaNameSimilarity.Calculate("Inception (2010)", "INCEPTION 2010"));
        }

        [Fact]
        public void Calculate_EmptyOrNull_Returns0() {
            Assert.Equal(0f, MediaNameSimilarity.Calculate("", "Inception"));
            Assert.Equal(0f, MediaNameSimilarity.Calculate("Inception", ""));
            Assert.Equal(0f, MediaNameSimilarity.Calculate(null, "Inception"));
        }

        [Fact]
        public void Calculate_SimilarNames_PartialScore() {
            // "Cinema" -> "CINEMA" (6), "Cinemas" -> "CINEMAS" (7); distance 1 -> (7-1)/7*100
            var score = MediaNameSimilarity.Calculate("Cinema", "Cinemas");
            Assert.InRange(score, 85f, 86f);
        }

        [Fact]
        public void Calculate_DisimilarNames_LowScore() {
            // "Cinema" vs "Quantum" share almost nothing after sanitization
            var score = MediaNameSimilarity.Calculate("Cinema", "Quantum");
            Assert.True(score < 50f, $"expected a low score, got {score}");
        }

        [Fact]
        public void Calculate_Levenshtein_KittenSitting() {
            // classic kitten/sitting has edit distance 3; target length 7 -> (7-3)/7*100
            var score = MediaNameSimilarity.Calculate("kitten", "sitting");
            Assert.InRange(score, 57f, 58f);
        }
    }
}