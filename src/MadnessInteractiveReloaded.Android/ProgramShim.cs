using System;

namespace MIR;

/// <summary>
/// Android shim providing <see cref="Program.BaseDirectory"/> expected by MIR game code
/// (since desktop Program.cs with DragonFruit CLI is excluded from the Android build).
/// </summary>
public static class Program
{
    public static string BaseDirectory => Environment.CurrentDirectory;
}
