using System.Text;
using LolAi.Tests;

Console.OutputEncoding = Encoding.UTF8;
// Run from the repository root. No network, no API key, no real screenshots.
await CatalogTests.Run();
await AnalysisTests.Run();
await AnalysisTests.Scenarios();
await ItemTests.Run();
await BuildAxesTests.Run();
await RecognitionTests.Run();
await LiveTests.Run();
Console.WriteLine($"{T.Passed} passed, {T.Failed} failed, {T.Skipped} skipped");
return T.Failed == 0 ? 0 : 1;
