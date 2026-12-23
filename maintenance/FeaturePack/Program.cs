using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Security.Cryptography;
using UnifierTSL.Packaging;

if (args.Length != 3) {
    Console.Error.WriteLine("FeaturePack <已发布插件.dll> <功能源码.cs> <输出目录>");
    return 2;
}
try {
    var original = File.ReadAllBytes(args[0]);
    var package = FeaturePackage.Read(original) ?? throw new InvalidDataException("基准 DLL 不含内嵌功能区。");
    var leaf = package.Owner + ".dll";
    if (!leaf.Equals(Path.GetFileName(args[0]), StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("插件文件名不匹配。");
    var output = Path.GetFullPath(Path.Combine(args[2], leaf));
    if (output.Equals(Path.GetFullPath(args[0]), StringComparison.OrdinalIgnoreCase))
        throw new IOException("请输出到独立发布目录。");
    var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(args[1]),
        CSharpParseOptions.Default.WithPreprocessorSymbols("UTSL_LIVE_PART"));
    var refs = new[] { "System.Runtime", "System.Collections", "System.Linq" }
        .Select(n => MetadataReference.CreateFromFile(Path.Combine(AppContext.BaseDirectory, "refs", n + ".dll")));
    var compilation = CSharpCompilation.Create(package.Owner + ".Feature", [tree], refs,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel:OptimizationLevel.Release,
            deterministic:true, nullableContextOptions:NullableContextOptions.Enable));
    var type = compilation.GetTypeByMetadataName("UtslFeatures.Feature");
    if (type?.GetMembers("Owner").OfType<IFieldSymbol>().SingleOrDefault()?.ConstantValue as string != package.Owner)
        throw new InvalidDataException("功能源码不属于 " + package.Owner);
    using var buffer = new MemoryStream();
    var result = compilation.Emit(buffer);
    if (!result.Success)
        throw new InvalidDataException(string.Join(Environment.NewLine, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
    var image = package.Pack(original, buffer.ToArray());
    Directory.CreateDirectory(args[2]);
    var temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try {
        File.WriteAllBytes(temp, image);
        File.Move(temp, output, true);
    } finally { if (File.Exists(temp)) File.Delete(temp); }
    Console.WriteLine($"{output}\nSHA256 {Convert.ToHexString(SHA256.HashData(image))}\nCore {package.CoreHash}");
    return 0;
} catch (Exception error) {
    Console.Error.WriteLine(error.Message);
    return 1;
}
