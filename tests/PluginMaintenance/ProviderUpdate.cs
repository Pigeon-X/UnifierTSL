using System;
namespace UtslFeatures;

internal static class Feature {
    internal const string Owner = "ProbeProvider";
    internal const string Contract = "probe/1";
    internal static Func<int,int> Create() => n => n == 1 ? 2 : n + 10;
}
