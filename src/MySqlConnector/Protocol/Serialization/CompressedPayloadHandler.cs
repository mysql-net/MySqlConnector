using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using MySqlConnector.Utilities;

namespace MySqlConnector.Protocol.Serialization;

internal sealed class CompressedPayloadHandler : IPayloadHandler
{
	public CompressedPayloadHandler(IByteHandler byteHandler)
	{
		m_uncompressedStream = new();
		m_uncompressedStreamByteHandler = new StreamByteHandler(m_uncompressedStream);
		m_byteHandler = byteHandler;
		m_bufferedByteReader = new();
		m_compressedBufferedByteReader = new();
		m_payloadCache = new();
	}

#if NET11_0_OR_GREATER
	// Creates a handler that uses zstd (instead of zlib) to compress each packet; the compressed protocol is otherwise identical.
	public CompressedPayloadHandler(IByteHandler byteHandler, bool isZstandard)
		: this(byteHandler) => m_isZstandard = isZstandard;
#endif

	public void Dispose()
	{
		Utility.Dispose(ref m_byteHandler);
		Utility.Dispose(ref m_uncompressedStreamByteHandler);
		Utility.Dispose(ref m_uncompressedStream);
#if !NET11_0_OR_GREATER
		Utility.Dispose(ref m_compressedStream);
#endif
	}

	public void StartNewConversation() =>
		m_compressedSequenceNumber = m_uncompressedSequenceNumber = 0;

	public void SetNextSequenceNumber(int sequenceNumber) =>
		throw new NotSupportedException();

	public IByteHandler ByteHandler
	{
		get => m_byteHandler!;
		set => throw new NotSupportedException();
	}

	public ValueTask<ArraySegment<byte>> ReadPayloadAsync(ProtocolErrorBehavior protocolErrorBehavior, IOBehavior ioBehavior)
	{
		using var compressedByteHandler = new CompressedByteHandler(this, protocolErrorBehavior);
		return ProtocolUtility.ReadPayloadAsync(m_bufferedByteReader, compressedByteHandler, static () => -1, m_payloadCache, protocolErrorBehavior, ioBehavior);
	}

	public async ValueTask WritePayloadAsync(ReadOnlyMemory<byte> payload, IOBehavior ioBehavior)
	{
		// break the payload up into (possibly more than one) uncompressed packets
		await ProtocolUtility.WritePayloadAsync(m_uncompressedStreamByteHandler!, GetNextUncompressedSequenceNumber, payload, ioBehavior).ConfigureAwait(false);

		if (m_uncompressedStream!.Length == 0)
			return;

		if (!m_uncompressedStream.TryGetBuffer(out var uncompressedData))
			throw new InvalidOperationException("Couldn't get uncompressed stream buffer.");

		await CompressAndWrite(uncompressedData, ioBehavior).ConfigureAwait(false);

		// reset the uncompressed stream to accept more data
		m_uncompressedStream.SetLength(0);
	}

	// Writes a complete packet that starts a conversation: 'packet' has its four-byte header, with sequence number zero.
	// It is compressed from the caller's buffer, without the copy into the uncompressed stream that a payload needs to get its header.
	public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, IOBehavior ioBehavior)
	{
		if (!MemoryMarshal.TryGetArray(packet, out var uncompressedData))
			throw new ArgumentException("The packet must be in an array.", nameof(packet));
		m_compressedSequenceNumber = 0;
		m_uncompressedSequenceNumber = 1;
		return CompressAndWrite(uncompressedData, ioBehavior);
	}

	public void PrepareForIdle()
	{
		m_bufferedByteReader.ReleaseLargeBuffer();
		m_compressedBufferedByteReader.ReleaseLargeBuffer();
		m_payloadCache.ArraySegment = default;
	}

	private async ValueTask<int> ReadBytesAsync(Memory<byte> buffer, ProtocolErrorBehavior protocolErrorBehavior, IOBehavior ioBehavior)
	{
		// satisfy the read from cache if possible
		int bytesToRead;
		if (m_remainingData.Count > 0)
		{
			bytesToRead = Math.Min(m_remainingData.Count, buffer.Length);
			m_remainingData.AsSpan(0, bytesToRead).CopyTo(buffer.Span);
			m_remainingData = m_remainingData.Slice(bytesToRead);
			return bytesToRead;
		}

		// read the compressed header (seven bytes)
		var headerReadBytes = await m_compressedBufferedByteReader.ReadBytesAsync(m_byteHandler!, 7, ioBehavior).ConfigureAwait(false);
		if (headerReadBytes.Count < 7)
		{
			if (protocolErrorBehavior == ProtocolErrorBehavior.Ignore)
				return default;
			throw new EndOfStreamException($"Wanted to read 7 bytes but only read {headerReadBytes.Count:d} when reading compressed packet header");
		}

		var payloadLength = (int) SerializationUtility.ReadUInt32(headerReadBytes.AsSpan(0, 3));
		var packetSequenceNumber = headerReadBytes.Array![headerReadBytes.Offset + 3];
		var uncompressedLength = (int) SerializationUtility.ReadUInt32(headerReadBytes.AsSpan(4, 3));

		// verify the compressed packet sequence number
		var expectedSequenceNumber = GetNextCompressedSequenceNumber();
		if (packetSequenceNumber != expectedSequenceNumber)
		{
			if (protocolErrorBehavior == ProtocolErrorBehavior.Ignore)
				return default;
			throw MySqlProtocolException.CreateForPacketOutOfOrder(expectedSequenceNumber, packetSequenceNumber);
		}

		// MySQL protocol resets the uncompressed sequence number back to the sequence number of this compressed packet.
		// This isn't in the documentation, but the code explicitly notes that uncompressed packets are modified by compression:
		//  - https://github.com/mysql/mysql-server/blob/c28e258157f39f25e044bb72e8bae1ff00989a3d/sql/net_serv.cc#L276
		//  - https://github.com/mysql/mysql-server/blob/c28e258157f39f25e044bb72e8bae1ff00989a3d/sql/net_serv.cc#L225-L227
		if (!m_isContinuationPacket)
			m_uncompressedSequenceNumber = packetSequenceNumber;

		// except this doesn't happen when uncompressed packets need to be broken up across multiple compressed packets
		m_isContinuationPacket = payloadLength == ProtocolUtility.MaxPacketSize || uncompressedLength == ProtocolUtility.MaxPacketSize;

		var payloadReadBytes = await m_compressedBufferedByteReader.ReadBytesAsync(m_byteHandler!, payloadLength, ioBehavior).ConfigureAwait(false);
		if (payloadReadBytes.Count < payloadLength)
		{
			if (protocolErrorBehavior == ProtocolErrorBehavior.Ignore)
				return default;
			throw new EndOfStreamException($"Wanted to read {payloadLength:d} bytes but only read {payloadReadBytes.Count:d} when reading compressed payload");
		}

		if (uncompressedLength == 0)
		{
			// data is uncompressed
			m_remainingData = payloadReadBytes;
		}
		else
		{
#if NET6_0_OR_GREATER
			var uncompressedData = new byte[uncompressedLength];
#if NET11_0_OR_GREATER
			if (!TryDecompress(payloadReadBytes.AsSpan(), uncompressedData, out var totalBytesRead))
			{
				// throw InvalidDataException for corrupt data to match ZLibStream
				if (protocolErrorBehavior == ProtocolErrorBehavior.Ignore)
					return default;
				throw new InvalidDataException($"Couldn't decompress {(m_isZstandard ? "zstd" : "zlib")} payload");
			}
#else
			using var compressedStream = new MemoryStream(payloadReadBytes.Array!, payloadReadBytes.Offset, payloadReadBytes.Count);
			using var decompressingStream = new ZLibStream(compressedStream, CompressionMode.Decompress);
			var totalBytesRead = decompressingStream.ReadAtLeast(uncompressedData, uncompressedLength, throwOnEndOfStream: false);
#endif
			if (totalBytesRead != uncompressedLength && protocolErrorBehavior == ProtocolErrorBehavior.Throw)
				throw new MySqlEndOfStreamException(uncompressedLength, totalBytesRead);

			m_remainingData = new(uncompressedData, 0, totalBytesRead);
#else
			// check CMF (Compression Method and Flags) and FLG (Flags) bytes for expected values
			var cmf = payloadReadBytes.Array![payloadReadBytes.Offset];
			var flg = payloadReadBytes.Array[payloadReadBytes.Offset + 1];
			if (cmf != 0x78 || ((flg & 0x20) == 0x20) || (((cmf * 256) + flg) % 31 != 0))
			{
				// CMF = 0x78: 32K Window Size + deflate compression
				// FLG & 0x20: has preset dictionary (not supported)
				// CMF*256+FLG is a multiple of 31: header checksum
				if (protocolErrorBehavior == ProtocolErrorBehavior.Ignore)
					return default;
				throw new NotSupportedException($"Unsupported zlib header: {cmf:X2}{flg:X2}");
			}

			// zlib format (https://www.ietf.org/rfc/rfc1950.txt) is: [two header bytes] [deflate-compressed data] [four-byte checksum]
			// .NET implements the middle part with DeflateStream; need to handle header and checksum explicitly
			const int headerSize = 2;
			const int checksumSize = 4;
			var uncompressedData = new byte[uncompressedLength];
			using var compressedStream = new MemoryStream(payloadReadBytes.Array, payloadReadBytes.Offset + headerSize, payloadReadBytes.Count - headerSize - checksumSize);
			using var decompressingStream = new DeflateStream(compressedStream, CompressionMode.Decompress);
			int bytesRead, totalBytesRead = 0;
			do
			{
				bytesRead = decompressingStream.Read(uncompressedData, totalBytesRead, uncompressedLength - totalBytesRead);
				totalBytesRead += bytesRead;
			} while (bytesRead > 0);
			if (totalBytesRead != uncompressedLength && protocolErrorBehavior == ProtocolErrorBehavior.Throw)
				throw new MySqlEndOfStreamException(uncompressedLength, totalBytesRead);
			m_remainingData = new(uncompressedData, 0, totalBytesRead);

			var checksum = Adler32.Calculate(uncompressedData.AsSpan(0, totalBytesRead));

			var adlerStartOffset = payloadReadBytes.Offset + payloadReadBytes.Count - 4;
			if (payloadReadBytes.Array[adlerStartOffset + 0] != ((checksum >> 24) & 0xFF) ||
				payloadReadBytes.Array[adlerStartOffset + 1] != ((checksum >> 16) & 0xFF) ||
				payloadReadBytes.Array[adlerStartOffset + 2] != ((checksum >> 8) & 0xFF) ||
				payloadReadBytes.Array[adlerStartOffset + 3] != (checksum & 0xFF))
			{
				if (protocolErrorBehavior == ProtocolErrorBehavior.Ignore)
					return default;
				throw new NotSupportedException("Invalid Adler-32 checksum of uncompressed data.");
			}
#endif
		}

		bytesToRead = Math.Min(m_remainingData.Count, buffer.Length);
		m_remainingData.AsSpan(0, bytesToRead).CopyTo(buffer.Span);
		m_remainingData = m_remainingData.Slice(bytesToRead);
		return bytesToRead;
	}

	private byte GetNextCompressedSequenceNumber() => m_compressedSequenceNumber++;

	private int GetNextUncompressedSequenceNumber() => m_uncompressedSequenceNumber++;

#if NET11_0_OR_GREATER
	private async ValueTask CompressAndWrite(ArraySegment<byte> remainingUncompressedData, IOBehavior ioBehavior)
	{
		var remainingUncompressedBytes = Math.Min(remainingUncompressedData.Count, ProtocolUtility.MaxPacketSize);

		// rent a buffer for the seven-byte header plus the worst-case compressed payload; because the worst case is never
		// smaller than the input, this buffer is also large enough when the payload has to be sent uncompressed
		var buffer = ArrayPool<byte>.Shared.Rent((int) GetMaxCompressedLength(remainingUncompressedBytes) + 7);
		try
		{
			var packetLength = WriteCompressedPacket(remainingUncompressedData.AsSpan(0, remainingUncompressedBytes), buffer);
			await m_byteHandler!.WriteBytesAsync(new ArraySegment<byte>(buffer, 0, packetLength), ioBehavior).ConfigureAwait(false);
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}

		remainingUncompressedData = remainingUncompressedData.Slice(remainingUncompressedBytes);
		if (remainingUncompressedData.Count != 0)
			await CompressAndWrite(remainingUncompressedData, ioBehavior).ConfigureAwait(false);
	}

	// Writes a compressed packet header, followed by 'uncompressedPayload', to 'buffer'; returns the total number of bytes written.
	private int WriteCompressedPacket(ReadOnlySpan<byte> uncompressedPayload, Span<byte> buffer)
	{
		// don't compress small packets, and send uncompressed if TryCompress can't fit the compressed data in the destination buffer
		var payloadLength = 0;
		if (uncompressedPayload.Length > c_minimumSizeToCompress &&
			TryCompress(uncompressedPayload, buffer[7..], out var compressedLength) &&
			compressedLength < uncompressedPayload.Length)
		{
			payloadLength = compressedLength;
		}

		uint uncompressedLength;
		if (payloadLength == 0)
		{
			// setting the length to 0 indicates sending uncompressed data
			uncompressedLength = 0;
			payloadLength = uncompressedPayload.Length;
			uncompressedPayload.CopyTo(buffer[7..]);
		}
		else
		{
			uncompressedLength = (uint) uncompressedPayload.Length;
		}

		SerializationUtility.WriteUInt32((uint) payloadLength, buffer[0..3]);
		buffer[3] = GetNextCompressedSequenceNumber();
		SerializationUtility.WriteUInt32(uncompressedLength, buffer[4..7]);
		return payloadLength + 7;
	}

	private long GetMaxCompressedLength(int uncompressedLength) =>
		m_isZstandard ? ZstandardEncoder.GetMaxCompressedLength(uncompressedLength) : ZLibEncoder.GetMaxCompressedLength(uncompressedLength);

	private bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
		m_isZstandard ? ZstandardEncoder.TryCompress(source, destination, out bytesWritten) : ZLibEncoder.TryCompress(source, destination, out bytesWritten);

	private bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
		m_isZstandard ? ZstandardDecoder.TryDecompress(source, destination, out bytesWritten) : ZLibDecoder.TryDecompress(source, destination, out bytesWritten);
#else
	private async ValueTask CompressAndWrite(ArraySegment<byte> remainingUncompressedData, IOBehavior ioBehavior)
	{
		var remainingUncompressedBytes = Math.Min(remainingUncompressedData.Count, ProtocolUtility.MaxPacketSize);

		// don't compress small packets
		var packet = default(ArraySegment<byte>);
		if (remainingUncompressedBytes > c_minimumSizeToCompress)
		{
			// compress after seven bytes kept free for the header, so that the packet is sent from the stream's own buffer
			var compressedStream = m_compressedStream!;
			compressedStream.SetLength(0);
			compressedStream.SetLength(7);
			compressedStream.Position = 7;

#if NET6_0_OR_GREATER
			using (var zlibStream = new ZLibStream(compressedStream, CompressionLevel.Optimal, leaveOpen: true))
				zlibStream.Write(remainingUncompressedData.Array!, remainingUncompressedData.Offset, remainingUncompressedBytes);
#else
			// write CMF: 32K window + deflate algorithm
			compressedStream.WriteByte(0x78);

			// write FLG: maximum compression + checksum
			compressedStream.WriteByte(0xDA);

			using (var deflateStream = new DeflateStream(compressedStream, CompressionLevel.Optimal, leaveOpen: true))
				deflateStream.Write(remainingUncompressedData.Array!, remainingUncompressedData.Offset, remainingUncompressedBytes);

			var checksum = Adler32.Calculate(remainingUncompressedData.AsSpan(0, remainingUncompressedBytes));
			compressedStream.WriteByte((byte) ((checksum >> 24) & 0xFF));
			compressedStream.WriteByte((byte) ((checksum >> 16) & 0xFF));
			compressedStream.WriteByte((byte) ((checksum >> 8) & 0xFF));
			compressedStream.WriteByte((byte) (checksum & 0xFF));
#endif

			if (!compressedStream.TryGetBuffer(out packet))
				throw new InvalidOperationException("Couldn't get compressed stream buffer.");
		}

		byte[]? rentedBuffer = null;
		try
		{
			var uncompressedLength = (uint) remainingUncompressedBytes;
			if (packet.Array is null || packet.Count - 7 >= remainingUncompressedBytes)
			{
				// setting the length to 0 indicates sending uncompressed data
				uncompressedLength = 0;
				rentedBuffer = ArrayPool<byte>.Shared.Rent(remainingUncompressedBytes + 7);
				Buffer.BlockCopy(remainingUncompressedData.Array!, remainingUncompressedData.Offset, rentedBuffer, 7, remainingUncompressedBytes);
				packet = new(rentedBuffer, 0, remainingUncompressedBytes + 7);
			}

			SerializationUtility.WriteUInt32((uint) (packet.Count - 7), packet.Array!, packet.Offset, 3);
			packet.Array![packet.Offset + 3] = GetNextCompressedSequenceNumber();
			SerializationUtility.WriteUInt32(uncompressedLength, packet.Array, packet.Offset + 4, 3);
			await m_byteHandler!.WriteBytesAsync(packet, ioBehavior).ConfigureAwait(false);
		}
		finally
		{
			if (rentedBuffer is not null)
				ArrayPool<byte>.Shared.Return(rentedBuffer);
		}

		remainingUncompressedData = remainingUncompressedData.Slice(remainingUncompressedBytes);
		if (remainingUncompressedData.Count != 0)
			await CompressAndWrite(remainingUncompressedData, ioBehavior).ConfigureAwait(false);
	}
#endif

	// CompressedByteHandler implements IByteHandler and delegates reading bytes back to the CompressedPayloadHandler class.
	private sealed class CompressedByteHandler : IByteHandler
	{
		public CompressedByteHandler(CompressedPayloadHandler compressedPayloadHandler, ProtocolErrorBehavior protocolErrorBehavior)
		{
			m_compressedPayloadHandler = compressedPayloadHandler;
			m_protocolErrorBehavior = protocolErrorBehavior;
		}

		public void Dispose()
		{
		}

		public int RemainingTimeout
		{
			get => m_compressedPayloadHandler.ByteHandler.RemainingTimeout;
			set => m_compressedPayloadHandler.ByteHandler.RemainingTimeout = value;
		}

		public ValueTask<int> ReadBytesAsync(Memory<byte> buffer, IOBehavior ioBehavior) =>
			m_compressedPayloadHandler.ReadBytesAsync(buffer, m_protocolErrorBehavior, ioBehavior);

		public ValueTask WriteBytesAsync(ReadOnlyMemory<byte> data, IOBehavior ioBehavior) => throw new NotSupportedException();

		private readonly CompressedPayloadHandler m_compressedPayloadHandler;
		private readonly ProtocolErrorBehavior m_protocolErrorBehavior;
	}

	// Don't compress small packets; 80 bytes is typically a good cutoff.
	private const int c_minimumSizeToCompress = 80;

	private readonly BufferedByteReader m_bufferedByteReader;
	private readonly BufferedByteReader m_compressedBufferedByteReader;
	private readonly ArraySegmentHolder<byte> m_payloadCache;
#if NET11_0_OR_GREATER
	private readonly bool m_isZstandard;
#else
	private MemoryStream? m_compressedStream = new();
#endif
	private MemoryStream? m_uncompressedStream;
	private IByteHandler? m_uncompressedStreamByteHandler;
	private IByteHandler? m_byteHandler;
	private byte m_compressedSequenceNumber;
	private byte m_uncompressedSequenceNumber;
	private ArraySegment<byte> m_remainingData;
	private bool m_isContinuationPacket;
}
