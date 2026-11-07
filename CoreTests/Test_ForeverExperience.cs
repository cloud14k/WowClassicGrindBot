using System;
using System.Linq;
using Core.Session;

namespace CoreTests;

internal static class Test_ForeverExperience
{
    public static void Run(string[] args)
    {
        DataConfig config = new() { Root = args.Length > 0 ? args[0] : "../json", Exp = "forever" };
        int[] values = ExperienceProvider.Get(config);
        if (values.Length != 59 || values[0] != 400 || values[31] != 54500 ||
            values[34] != 67100 || values[44] != 117500 || values[58] != 209800 ||
            values.Sum() != 4084700 || ExperienceProvider.MaxLevel != 60)
            throw new InvalidOperationException("Forever experience data does not match build 1.60.1.70790.");
        _ = new LocalGrindSessionDAO(config);
        Console.WriteLine("Forever experience and session initialization: PASS");
    }
}
