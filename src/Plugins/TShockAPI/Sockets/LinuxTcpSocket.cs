/*
TShock, a server mod for Terraria
Copyright (C) 2011-2019 Pryaxis & TShock Contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <http://www.gnu.org/licenses/>.
*/

﻿using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Terraria;
using Terraria.Localization;
using Terraria.Net;
using Terraria.Net.Sockets;
using UnifiedServerProcess;

namespace TShockAPI.Sockets
{
	public class LinuxTcpSocket : ISocket
	{
		public byte[] _packetBuffer = new byte[1024];

		public int _packetBufferLength;

		public List<object> _callbackBuffer = new List<object>();

		public int _messagesInQueue;

		public TcpClient _connection;

		public RemoteAddress? _remoteAddress;

		public bool _isListening;

		public int MessagesInQueue
		{
			get
			{
				return this._messagesInQueue;
			}
		}

		public LinuxTcpSocket()
		{
			this._connection = new TcpClient();
			this._connection.NoDelay = true;
		}

		public LinuxTcpSocket(TcpClient tcpClient)
		{
			this._connection = tcpClient;
			this._connection.NoDelay = true;
			try
			{
				var socket = tcpClient.Client;
				socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
				socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
				socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
				socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
			}
			catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
			{
				TShock.Log.Warning($"TCP keepalive unavailable: {ex.Message}");
			}
			IPEndPoint iPEndPoint = (IPEndPoint)tcpClient.Client.RemoteEndPoint!;
			this._remoteAddress = new TcpAddress(iPEndPoint.Address, iPEndPoint.Port);
		}

		void ISocket.Close(RootContext root)
		{
			this._remoteAddress = null;
			this._connection.Close();
		}

		bool ISocket.IsConnected(RootContext root)
		{
			return this._connection != null && this._connection.Client != null && this._connection.Connected;
		}

		void ISocket.Connect(RootContext root, RemoteAddress address)
		{
			TcpAddress tcpAddress = (TcpAddress)address;
			this._connection.Connect(tcpAddress.Address, tcpAddress.Port);
			this._remoteAddress = address;
		}

		// RemoteClient.Reset waits for the receive completion before releasing its slot.
		// EndRead must use the stream that began the read, even after the socket closes.
		private sealed class PendingRead(NetworkStream stream, SocketReceiveCallback callback, object state)
		{
			public void Finish(IAsyncResult result)
			{
				int length;
				try { length = stream.EndRead(result); }
				catch (Exception ex) when (IsDisconnect(ex)) { length = 0; }
				catch (Exception ex)
				{
					TShock.Log.Error(ex.ToString());
					length = 0;
				}
				// A callback failure is not a second transport completion.
				try { callback(state, length); }
				catch (Exception ex) { TShock.Log.Error(ex.ToString()); }
			}
		}

		private static bool IsDisconnect(Exception error) =>
			error is InvalidOperationException or System.IO.IOException or SocketException;

		private void SendCallback(IAsyncResult result)
		{
			object[] expr_0B = (object[])result.AsyncState!;
			RootContext root = (RootContext)expr_0B[2];
			LegacyNetBufferPool.ReturnBuffer((byte[])expr_0B[1]);
			Tuple<SocketSendCallback, object> tuple = (Tuple<SocketSendCallback, object>)expr_0B[0];
			try
			{
				this._connection.GetStream().EndWrite(result);
				tuple.Item1(tuple.Item2);
			}
			catch (Exception)
			{
				((ISocket)this).Close(root);
			}
		}

		void ISocket.AsyncSend(RootContext root, byte[] data, int offset, int size, SocketSendCallback callback, object state)
		{
			byte[] array = LegacyNetBufferPool.RequestBuffer(data, offset, size);
			this._connection.GetStream().BeginWrite(array, 0, size, new AsyncCallback(this.SendCallback), new object[]
			{
				new Tuple<SocketSendCallback, object>(callback, state),
				array,
				root
			});
		}

		void ISocket.AsyncReceive(RootContext root, byte[] data, int offset, int size, SocketReceiveCallback callback, object state)
		{
			try
			{
				var stream = _connection.GetStream();
				stream.BeginRead(data, offset, size, new PendingRead(stream, callback, state).Finish, null);
			}
			catch (Exception ex) when (IsDisconnect(ex))
			{
				// Close raced with GetStream/BeginRead. No async operation was scheduled.
				callback(state, 0);
			}
		}

		bool ISocket.IsDataAvailable(RootContext root)
		{
			return this._connection.Client?.Poll(0, SelectMode.SelectRead) == true;
		}

		RemoteAddress? ISocket.GetRemoteAddress()
		{
			return this._remoteAddress;
		}

		bool ISocket.StartListening(RootContext root, SocketConnectionAccepted callback)
		{
			throw new NotImplementedException();
		}

		void ISocket.StopListening()
		{
			this._isListening = false;
		}

        public void AsyncSendNoCopy(RootContext root, byte[] data, int offset, int size, SocketSendCallback callback, object? state = null) {
            byte[] array = LegacyNetBufferPool.RequestBuffer(data, offset, size);
            this._connection.GetStream().BeginWrite(array, 0, size, new AsyncCallback(this.SendCallback), new object[]
            {
                new Tuple<SocketSendCallback, object>(callback, state),
                array,
                root
            });
        }

        public void AsyncSend(RootContext root, ReadOnlyMemory<byte> data, SocketSendCallback callback, object? state = null) {
            byte[] array = LegacyNetBufferPool.RequestBuffer(data.Length);
			data.CopyTo(array);
            this._connection.GetStream().BeginWrite(array, 0, data.Length, new AsyncCallback(this.SendCallback), new object[]
            {
                new Tuple<SocketSendCallback, object>(callback, state),
                array,
                root
            });
        }
    }
}
