namespace Heimdall.Backend.Tests;

using System.Text.RegularExpressions;
using Google.Protobuf.Reflection;
using Xunit;

/// <summary>
/// The fleet simulator's Python protobuf modules (<c>simulators/fleet/proto/*_pb2.py</c>, generated with
/// <c>just sim-protos</c>) must describe the same messages as src/shared/Heimdall.Contracts/Protos, which the backend and the
/// agent are built from. Stale ones kept the simulator on the old-agent path: it could not send
/// <c>SystemInfoRequest.coverage</c> or <c>replayed</c>. Both sides embed the serialized FileDescriptorProto that
/// protoc produced from the .proto file; they must be equal.
/// </summary>
public class SimulatorProtoStubTests
{
    public static IEnumerable<object[]> Stubs() => new[]
    {
        new object[] { "system_info_pb2.py" },
        new object[] { "telemetry_pb2.py" },
    };

    private static FileDescriptor CSharpDescriptor(string stub) => stub switch
    {
        "system_info_pb2.py" => Heimdall.Shared.Protos.SystemInfoReflection.Descriptor,
        "telemetry_pb2.py" => Heimdall.Shared.Protos.Telemetry.TelemetryReflection.Descriptor,
        _ => throw new ArgumentOutOfRangeException(nameof(stub)),
    };

    [Theory]
    [MemberData(nameof(Stubs))]
    public void PythonStub_DescribesTheSameProtoAsTheContracts(string stub)
    {
        string source = File.ReadAllText(TestRepository.PathOf("simulators", "fleet", "proto", stub));
        var literal = Regex.Match(source, @"AddSerializedFile\(b'((?:[^'\\]|\\.)*)'\)");
        Assert.True(literal.Success, $"{stub} has no serialized descriptor");

        var python = FileDescriptorProto.Parser.ParseFrom(PythonBytes(literal.Groups[1].Value));
        var contracts = FileDescriptorProto.Parser.ParseFrom(CSharpDescriptor(stub).SerializedData);

        // Compared as messages (field order and protoc version do not matter), names first for a readable failure.
        Assert.Equal(contracts.MessageType.Select(m => m.Name), python.MessageType.Select(m => m.Name));
        foreach (var message in contracts.MessageType)
        {
            var other = python.MessageType.Single(m => m.Name == message.Name);
            Assert.Equal(message.Field.Select(f => $"{f.Name}={f.Number}"), other.Field.Select(f => $"{f.Name}={f.Number}"));
        }
        // The C# build compiles Protos/<file>.proto, the recipe <file>.proto from inside Protos/: only the name differs.
        Assert.Equal(Path.GetFileName(contracts.Name), python.Name);
        python.Name = contracts.Name;
        Assert.Equal(contracts, python);
    }

    /// <summary>Decodes the body of a Python bytes literal as protoc's Python generator writes it.</summary>
    private static byte[] PythonBytes(string body)
    {
        var bytes = new List<byte>(body.Length);
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c != '\\')
            {
                bytes.Add((byte)c);
                continue;
            }
            char e = body[++i];
            switch (e)
            {
                case 'x':
                    bytes.Add(Convert.ToByte(body.Substring(i + 1, 2), 16));
                    i += 2;
                    break;
                case 'n': bytes.Add((byte)'\n'); break;
                case 'r': bytes.Add((byte)'\r'); break;
                case 't': bytes.Add((byte)'\t'); break;
                case '\\': bytes.Add((byte)'\\'); break;
                case '\'': bytes.Add((byte)'\''); break;
                case '"': bytes.Add((byte)'"'); break;
                case >= '0' and <= '7':
                    int end = i;
                    while (end < body.Length && end < i + 3 && body[end] is >= '0' and <= '7') end++;
                    bytes.Add(Convert.ToByte(body[i..end], 8));
                    i = end - 1;
                    break;
                default:
                    throw new FormatException($"Unknown escape \\{e} in a Python bytes literal");
            }
        }
        return bytes.ToArray();
    }
}
