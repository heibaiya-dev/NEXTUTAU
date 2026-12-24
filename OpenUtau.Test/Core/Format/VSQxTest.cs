using System.IO;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Format {
    public class VSQxTest {
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        public void ImportsNotesAndAppliesSensitivityInTickOrder(int version) {
            string xml = version == 3 ? $"""
                <vsq3 xmlns="{VSQx.vsq3NameSpace}">
                  <masterTrack>
                    <seqName>Test</seqName><comment/><resolution>480</resolution><preMeasure>1</preMeasure>
                    <timeSig><posMes>0</posMes><nume>4</nume><denomi>4</denomi></timeSig>
                    <tempo><posTick>0</posTick><bpm>12000</bpm></tempo>
                  </masterTrack>
                  <vsTrack><vsTrackNo>0</vsTrackNo><musicalPart>
                    <partName>A</partName><comment/><posTick>1920</posTick><playTime>480</playTime>
                    <mCtrl><posTick>240</posTick><attr id="PIT">-8192</attr></mCtrl>
                    <mCtrl><posTick>120</posTick><attr id="PBS">5</attr></mCtrl>
                    <mCtrl><posTick>0</posTick><attr id="PIT">8191</attr></mCtrl>
                    <mCtrl><posTick>120</posTick><attr id="PIT">8191</attr></mCtrl>
                    <note><posTick>60</posTick><durTick>360</durTick><noteNum>63</noteNum><velocity>64</velocity><lyric>la</lyric></note>
                  </musicalPart></vsTrack>
                </vsq3>
                """ : $"""
                <vsq4 xmlns="{VSQx.vsq4NameSpace}">
                  <masterTrack>
                    <seqName>Test</seqName><comment/><resolution>480</resolution><preMeasure>1</preMeasure>
                    <timeSig><m>0</m><nu>4</nu><de>4</de></timeSig>
                    <tempo><t>0</t><v>12000</v></tempo>
                  </masterTrack>
                  <vsTrack><tNo>0</tNo><vsPart>
                    <name>A</name><comment/><t>1920</t><playTime>480</playTime>
                    <cc><t>240</t><v id="P">-8192</v></cc>
                    <cc><t>120</t><v id="S">5</v></cc>
                    <cc><t>0</t><v id="P">8191</v></cc>
                    <cc><t>120</t><v id="P">8191</v></cc>
                    <note><t xmlns="urn:other">0</t><t>60</t><dur>360</dur><n>63</n><v>64</v><y>la</y></note>
                  </vsPart></vsTrack>
                </vsq4>
                """;
            string path = Path.GetTempFileName();
            try {
                File.WriteAllText(path, xml);
                var part = Assert.IsType<UVoicePart>(Assert.Single(VSQx.Load(path).parts));
                Assert.Equal(0, part.position);
                var note = Assert.Single(part.notes);
                Assert.Equal((60, 360, 63, "la"), (note.position, note.duration, note.tone, note.lyric));
                var curve = Assert.Single(part.curves);
                Assert.Equal(Ustx.PITD, curve.abbr);
                Assert.Equal(200, curve.Sample(0));
                Assert.Equal(500, curve.Sample(120));
                Assert.Equal(-500, curve.Sample(240));
            } finally {
                File.Delete(path);
            }
        }
    }
}
