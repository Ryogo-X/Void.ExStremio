using Void.EXStremio.Web.Models;

namespace Void.EXStremio.Web.Tests.Unit {
    public class ExtendedMetaTests {
        [Theory]
        [InlineData("2010", 2010)]
        [InlineData("1995", 1995)]
        public void GetYear_SingleYear_Parsed(string year, int expected) {
            Assert.Equal(expected, new ExtendedMeta { Year = year }.GetYear());
        }

        [Theory]
        [InlineData("2010-2011", 2010)]
        [InlineData("2008–2013", 2008)] // en-dash range
        public void GetYear_Range_UsesFirstYear(string year, int expected) {
            Assert.Equal(expected, new ExtendedMeta { Year = year }.GetYear());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void GetYear_Missing_ReturnsNull(string? year) {
            Assert.Null(new ExtendedMeta { Year = year }.GetYear());
        }

        [Theory]
        [InlineData("unknown")]
        [InlineData("20th century")]
        [InlineData("-")]
        [InlineData("–")] // dash-only range leaves no parts to parse
        public void GetYear_NonNumeric_ReturnsNull(string year) {
            Assert.Null(new ExtendedMeta { Year = year }.GetYear());
        }

        [Fact]
        public void Extend_MergesLocalizedTitlesWithoutDuplicates() {
            var meta = new ExtendedMeta();
            meta.LocalizedTitles.Add(new LocalizedTitle("en", "Inception"));
            meta.LocalizedTitles.Add(new LocalizedTitle("ru", "Начало"));

            var other = new ExtendedMeta();
            other.LocalizedTitles.Add(new LocalizedTitle("en", "Inception")); // duplicate lang+title
            other.LocalizedTitles.Add(new LocalizedTitle("fr", "Beginning"));

            meta.Extend(other);

            Assert.Equal(3, meta.LocalizedTitles.Count);
            Assert.Contains(meta.LocalizedTitles, x => x.LangCode == "fr");
        }

        [Fact]
        public void Extend_MergesAlternativeTitlesWithoutDuplicates() {
            var meta = new ExtendedMeta();
            meta.AlternativeTitles.Add("Inception");

            var other = new ExtendedMeta();
            other.AlternativeTitles.Add("Inception"); // duplicate
            other.AlternativeTitles.Add("Начало");

            meta.Extend(other);

            Assert.Equal(2, meta.AlternativeTitles.Count);
            Assert.Contains("Начало", meta.AlternativeTitles);
        }
    }
}