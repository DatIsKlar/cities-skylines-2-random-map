using System;

/// `Preview noisetest` / `noisebench`: retained as scalar no-op entry points after removing the unused SIMD experiment.
internal static class NoiseTest
{
    public static int Run()
    {
        Console.WriteLine("noisetest: scalar noise active");
        return 0;
    }

    public static int Bench()
    {
        Console.WriteLine("noisebench: scalar noise only");
        return 0;
    }
}
