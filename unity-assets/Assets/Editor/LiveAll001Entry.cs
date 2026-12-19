using UnityEditor;
using UnityEngine;

// Batch entry point driven by -executeMethod from the command line.
public static class LiveAll001Entry
{
    public static void Run()
    {
        LiveAll001Probe.Start();
    }
}
