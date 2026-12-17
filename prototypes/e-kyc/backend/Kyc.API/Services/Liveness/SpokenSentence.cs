using System.Security.Cryptography;

namespace Kyc.API.Services.Liveness;

/// <summary>
/// A fresh sentence for the applicant to read aloud on each attempt (decision D15). It is an interaction only: no sound is
/// recorded, nothing checks that it was read, and reading it never counts as evidence that a live person is present.
/// </summary>
public static class SpokenSentence
{
    private static readonly string[] Numbers = ["Two", "Three", "Four", "Five", "Six", "Seven", "Eight", "Nine"];
    private static readonly string[] Colours = ["blue", "green", "red", "yellow", "white", "orange", "silver", "purple"];
    private static readonly string[] Things = ["kites", "boats", "birds", "lamps", "clouds", "bells", "leaves", "wheels"];
    private static readonly string[] Moves = ["drift above", "rest beside", "move past", "circle around", "wait near", "shine over"];
    private static readonly string[] Adjectives = ["quiet", "busy", "old", "little", "sunny", "narrow"];
    private static readonly string[] Places = ["market", "garden", "river", "station", "harbour", "village"];

    public static string Next()
    {
        static string Pick(string[] words) => words[RandomNumberGenerator.GetInt32(words.Length)];
        return $"{Pick(Numbers)} {Pick(Colours)} {Pick(Things)} {Pick(Moves)} the {Pick(Adjectives)} {Pick(Places)}.";
    }
}
