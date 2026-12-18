// .______ _____ ___________   _______   ___   _ _____
//  | ___ \  ___|  ___| ___ \ /  ___\ \ / / \ | /  __ \
//  | |_/ / |__ | |__ | |_/ / \ `--. \ V /|  \| | /  \/
//  |  __/|  __||  __||    /   `--. \ \ / | . ` | |
//  | |   | |___| |___| |\ \  /\__/ / | | | |\  | \__/
//  \_|   \____/\____/\_| \_| \____/  \_/ \_| \_/\____/
//  This software is licensed under the GNU AFFERO GENERAL PUBLIC LICENSE v3

namespace PeerSync.Network;

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using K4os.Compression.LZ4;

public class Connection : IDisposable
{
	private const int ReadBufferSize = 1024;

	private readonly CancellationTokenSource tokenSource = new();
	private readonly TcpClient client;
	private readonly NetworkStream stream;

	public Connection(TcpClient client)
	{
		this.client = client;
		this.stream = client.GetStream();

		this.EndPoint = client.Client.RemoteEndPoint;

		Task.Run(this.Receive, this.tokenSource.Token);
	}

	public delegate void ObjectDelegate(Connection connection, PacketTypes type, byte[] data);

	public event ConnectionDelegate? Disconnected;
	public event ObjectDelegate? Received;

	public string Name { get; set; } = string.Empty;
	public EndPoint? EndPoint { get; private set; }
	public bool IsConnected => this.client.Connected;

	public void Dispose()
	{
		if (!this.tokenSource.IsCancellationRequested)
			this.tokenSource.Cancel();

		this.tokenSource.Dispose();
		this.stream.Dispose();
		this.client.Dispose();
	}

	public void Send(PacketTypes type, byte[] data)
	{
		if (data.Length > 1024 * 1024 * 10)
			throw new Exception($"chunk {type} too large ({data.Length} bytes)");

		try
		{
			data = LZ4Pickler.Pickle(data, LZ4Level.L12_MAX);

			lock (this.stream)
			{
				byte[] lengthBytes = BitConverter.GetBytes(data.Length);
				this.stream.Write((byte[])[(byte)type]);
				this.stream.Write(lengthBytes);
				this.stream.Write(data);
				this.stream.Write(lengthBytes);
			}
		}
		catch (TaskCanceledException)
		{
		}
		catch (SocketException ex)
		{
			if (ex.ErrorCode == 10053)
			{
				this.Disconnected?.Invoke(this);
				this.Dispose();
			}
			else
			{
				Plugin.Log.Error(ex, "Error sending data");
			}
		}
		catch (Exception ex)
		{
			Plugin.Log.Error(ex, "Error sending data");
		}
	}

	private async Task Receive()
	{
		while (!this.tokenSource.IsCancellationRequested)
		{
			try
			{
				byte[] typeBytes = new byte[1];
				await this.stream.ReadExactlyAsync(typeBytes, 0, 1, this.tokenSource.Token);

				byte[] chunkLengthBytes = new byte[sizeof(int)];
				await this.stream.ReadExactlyAsync(chunkLengthBytes, 0, sizeof(int), this.tokenSource.Token);

				int chunkLength = BitConverter.ToInt32(chunkLengthBytes);

				if (chunkLength < 0 || chunkLength > 1024 * 1024 * 10)
					throw new Exception($"chunk {typeBytes[0]} invalid size. ({chunkLength} bytes)");

				byte[] data = new byte[chunkLength];

				int bytesToReceive = chunkLength;
				int bytesReceived = 0;
				while (bytesToReceive > 0 && !this.tokenSource.IsCancellationRequested)
				{
					int availableBytes = Math.Min(this.client.Available, Math.Min(ReadBufferSize, bytesToReceive));
					if (availableBytes <= 0)
					{
						await Task.Delay(10, this.tokenSource.Token);
						continue;
					}

					await this.stream.ReadExactlyAsync(data, bytesReceived, availableBytes, this.tokenSource.Token);

					bytesReceived += availableBytes;
					bytesToReceive -= availableBytes;
				}

				byte[] chunkVerifyLengthBytes = new byte[sizeof(int)];
				await this.stream.ReadExactlyAsync(chunkVerifyLengthBytes, 0, sizeof(int), this.tokenSource.Token);
				int chunkVerifyLength = BitConverter.ToInt32(chunkVerifyLengthBytes);

				if (chunkVerifyLength != chunkLength)
					throw new Exception("Chunk length failed to verify");

				try
				{
					data = LZ4Pickler.Unpickle(data);

					////Plugin.Log.Information($"Received object: {typeBytes[0]} of length: {data.Length}");
					this.Received?.Invoke(this, (PacketTypes)typeBytes[0], data);
				}
				catch (Exception ex)
				{
					Plugin.Log.Error(ex, "Error invoking received callbacks");
				}
			}
			catch(ObjectDisposedException)
			{
				// Just abort out
				Plugin.Log.Information($"Connection receive loop disposed.");
			}
			catch (OperationCanceledException)
			{
				this.Dispose();
			}
			catch (IOException)
			{
				this.Dispose();
				this.Disconnected?.Invoke(this);
			}
			catch (Exception ex)
			{
				Plugin.Log.Error(ex, $"error in receiving chunk");
				return;
			}
		}
	}
}