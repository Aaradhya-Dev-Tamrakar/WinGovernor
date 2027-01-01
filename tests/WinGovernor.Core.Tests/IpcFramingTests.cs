using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using WinGovernor.Core;

namespace WinGovernor.Core.Tests;

public sealed class IpcFramingTests
{
    [Fact]
    public async Task Roundtrip_WritesAndReadsRequestAndResponse()
    {
        using var stream = new MemoryStream();
        var request = new IpcRequest(
            IpcProtocol.ProtocolVersion,
            IpcMethods.CpuStatus,
            JsonSerializer.SerializeToElement(new { topCount = 7 }, IpcJson.Options),
            RequestId: "req-1");

        var response = new IpcResponse(
            IpcProtocol.ProtocolVersion,
            Ok: true,
            Result: JsonSerializer.SerializeToElement(
                new BoostStatusDto("WorkMode", ["None", "GameMode", "WorkMode"]),
                IpcJson.Options),
            Error: null,
            RequestId: "req-1");

        await IpcFraming.WriteMessageAsync(stream, request);
        await IpcFraming.WriteMessageAsync(stream, response);

        stream.Position = 0;

        IpcRequest? decodedReq = await IpcFraming.ReadMessageAsync<IpcRequest>(stream);
        IpcResponse? decodedResp = await IpcFraming.ReadMessageAsync<IpcResponse>(stream);
        IpcRequest? eof = await IpcFraming.ReadMessageAsync<IpcRequest>(stream);

        Assert.NotNull(decodedReq);
        Assert.Equal(IpcProtocol.ProtocolVersion, decodedReq.ProtocolVersion);
        Assert.Equal(IpcMethods.CpuStatus, decodedReq.Method);
        Assert.Equal("req-1", decodedReq.RequestId);
        Assert.Equal(7, decodedReq.Params!.Value.GetProperty("topCount").GetInt32());

        Assert.NotNull(decodedResp);
        Assert.True(decodedResp.Ok);
        Assert.Null(decodedResp.Error);
        var boost = decodedResp.Result!.Value.Deserialize<BoostStatusDto>(IpcJson.Options);
        Assert.NotNull(boost);
        Assert.Equal("WorkMode", boost.ActiveProfile);
        Assert.Equal(3, boost.AvailableProfiles.Length);

        Assert.Null(eof);
    }

    [Fact]
    public async Task ReadMessageAsync_EmptyStream_ReturnsNull()
    {
        using var stream = new MemoryStream();
        IpcRequest? result = await IpcFraming.ReadMessageAsync<IpcRequest>(stream);
        Assert.Null(result);
    }

    [Fact]
    public async Task WriteMessageAsync_OversizedPayload_ThrowsInvalidDataException()
    {
        using var stream = new MemoryStream();
        string huge = new('a', IpcProtocol.MaxMessageBytes + 128);
        var request = new IpcRequest(IpcProtocol.ProtocolVersion, IpcMethods.SystemStatus, RequestId: huge);

        await Assert.ThrowsAsync<InvalidDataException>(() => IpcFraming.WriteMessageAsync(stream, request));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(IpcProtocol.MaxMessageBytes + 1)]
    public async Task ReadMessageAsync_InvalidFrameLength_ThrowsInvalidDataException(int declaredLength)
    {
        byte[] buffer = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, declaredLength);
        using var stream = new MemoryStream(buffer);

        await Assert.ThrowsAsync<InvalidDataException>(() => IpcFraming.ReadMessageAsync<IpcRequest>(stream));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReadMessageAsync_TruncatedHeader_ThrowsInvalidDataException(int partialHeaderBytes)
    {
        using var stream = new MemoryStream(new byte[partialHeaderBytes]);
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcFraming.ReadMessageAsync<IpcRequest>(stream));
    }

    [Fact]
    public async Task ReadMessageAsync_TruncatedPayload_ThrowsInvalidDataException()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"protocolVersion\":1,\"method\":\"system.status\"}");
        byte[] frame = new byte[4 + payload.Length - 5];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payload.Length);
        payload.AsSpan(0, payload.Length - 5).CopyTo(frame.AsSpan(4));

        using var stream = new MemoryStream(frame);
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcFraming.ReadMessageAsync<IpcRequest>(stream));
    }

    [Fact]
    public async Task ReadMessageAsync_MalformedJson_ThrowsInvalidDataException()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{not-valid-json");
        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payload.Length);
        payload.CopyTo(frame.AsSpan(4));

        using var stream = new MemoryStream(frame);
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcFraming.ReadMessageAsync<IpcRequest>(stream));
    }

    [Fact]
    public async Task ReadMessageAsync_ChunkedOneByteReads_ReassemblesFrameCorrectly()
    {
        using var backing = new MemoryStream();
        var original = new IpcRequest(
            IpcProtocol.ProtocolVersion,
            IpcMethods.HangsList,
            JsonSerializer.SerializeToElement(new { limit = 25 }, IpcJson.Options),
            RequestId: "chunked-req");

        await IpcFraming.WriteMessageAsync(backing, original);
        byte[] rawBytes = backing.ToArray();

        using var chunked = new ChunkedReadStream(rawBytes, maxChunkSize: 1);
        IpcRequest? decoded = await IpcFraming.ReadMessageAsync<IpcRequest>(chunked);

        Assert.NotNull(decoded);
        Assert.Equal(original.Method, decoded.Method);
        Assert.Equal(original.RequestId, decoded.RequestId);
        Assert.Equal(25, decoded.Params!.Value.GetProperty("limit").GetInt32());

        IpcRequest? eof = await IpcFraming.ReadMessageAsync<IpcRequest>(chunked);
        Assert.Null(eof);
    }

    private sealed class ChunkedReadStream(byte[] data, int maxChunkSize) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = data.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(Math.Min(count, maxChunkSize), remaining);
            Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int remaining = data.Length - _offset;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            int toCopy = Math.Min(Math.Min(buffer.Length, maxChunkSize), remaining);
            data.AsMemory(_offset, toCopy).CopyTo(buffer);
            _offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
