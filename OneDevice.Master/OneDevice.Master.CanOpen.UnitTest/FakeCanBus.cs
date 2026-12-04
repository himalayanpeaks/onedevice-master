using System.Buffers.Binary;
using OneDevice.Master.CanOpen.Products;

namespace OneDevice.Master.CanOpen.UnitTest;

/// <summary>
///     CAN bus with simulated CANopen nodes: each node is an SDO server (expedited and segmented transfers) over a
///     small object dictionary, and reacts to NMT commands. Answers are delivered synchronously from <see cref="Send" />.
/// </summary>
internal sealed class FakeCanBus : ICanBus
{
    public Dictionary<int, FakeNode> Nodes { get; } = new();
    public List<CanFrame> Sent { get; } = [];
    public bool IsOpen { get; private set; }
    public string? OpenedAdapter { get; private set; }
    public int OpenedBitrate { get; private set; }

    public event Action<CanFrame>? FrameReceived;

    public FakeNode AddNode(int nodeId)
    {
        var node = new FakeNode(nodeId, this);
        Nodes[nodeId] = node;
        return node;
    }

    public void Open(string adapter, int bitrateKbit)
    {
        if (adapter == "missing") throw new CanBusException("No Ixxat adapter 'missing' found.");
        OpenedAdapter = adapter;
        OpenedBitrate = bitrateKbit;
        IsOpen = true;
    }

    public void Close() => IsOpen = false;
    public void Dispose() => Close();

    public void Send(CanFrame frame)
    {
        if (!IsOpen) throw new CanBusException("not open");
        lock (Sent) Sent.Add(frame);
        if (frame.Id == 0x000)
        {
            foreach (var node in Nodes.Values)
                if (frame.Data[1] == 0 || frame.Data[1] == node.NodeId)
                    node.OnNmt((NmtCommand)frame.Data[0]);
            return;
        }

        if (frame.Id is >= 0x601 and <= 0x67F && Nodes.TryGetValue((int)frame.Id - 0x600, out var target))
            target.OnSdo(frame.Data);
    }

    /// <summary>A frame "from the bus", e.g. a heartbeat or TPDO.</summary>
    public void Inject(uint id, params byte[] data) => FrameReceived?.Invoke(new CanFrame(id, data));

    internal void Reply(uint id, byte[] data) => FrameReceived?.Invoke(new CanFrame(id, data));

    public List<CanFrame> SentTo(uint id)
    {
        lock (Sent) return Sent.Where(f => f.Id == id).ToList();
    }
}

internal sealed class FakeNode(int nodeId, FakeCanBus bus)
{
    public int NodeId { get; } = nodeId;
    public Dictionary<(int Index, int Sub), byte[]> Objects { get; } = new();
    public HashSet<(int Index, int Sub)> ReadOnly { get; } = [];
    public HashSet<(int Index, int Sub)> WriteOnly { get; } = [];
    public NmtState State { get; private set; } = NmtState.PreOperational;

    /// <summary>The node ignores SDO requests (as if it were not there).</summary>
    public bool Silent { get; set; }

    private byte[]? _upload;
    private int _uploadOffset;
    private (int Index, int Sub, List<byte> Data, int Size)? _download;

    public FakeNode Set(int index, int sub, params byte[] value)
    {
        Objects[(index, sub)] = value;
        return this;
    }

    public FakeNode SetU32(int index, int sub, uint value)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, value);
        return Set(index, sub, data);
    }

    public void OnNmt(NmtCommand command)
    {
        State = command switch
        {
            NmtCommand.Start => NmtState.Operational,
            NmtCommand.Stop => NmtState.Stopped,
            NmtCommand.EnterPreOperational => NmtState.PreOperational,
            _ => NmtState.PreOperational
        };
        if (command is NmtCommand.ResetNode or NmtCommand.ResetCommunication)
            bus.Reply((uint)(0x700 + NodeId), [0x00]); // boot-up
    }

    public void OnSdo(byte[] request)
    {
        if (Silent) return;
        var cs = request[0];
        var index = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(1));
        var sub = request[3];
        switch (cs >> 5)
        {
            case 2: // initiate upload
                if (!Objects.TryGetValue((index, sub), out var value)) { Abort(index, sub, 0x06020000); return; }
                if (WriteOnly.Contains((index, sub))) { Abort(index, sub, 0x06010001); return; }
                if (value.Length <= 4)
                {
                    var r = Frame((byte)(0x43 | (4 - value.Length) << 2), index, sub);
                    value.CopyTo(r, 4);
                    Respond(r);
                }
                else
                {
                    _upload = value;
                    _uploadOffset = 0;
                    var r = Frame(0x41, index, sub);
                    BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), (uint)value.Length);
                    Respond(r);
                }
                return;
            case 3: // upload segment
            {
                if (_upload == null) { Abort(0, 0, 0x05040001); return; }
                var toggle = cs >> 4 & 1;
                var chunk = Math.Min(7, _upload.Length - _uploadOffset);
                var last = _uploadOffset + chunk == _upload.Length;
                var r = new byte[8];
                r[0] = (byte)(toggle << 4 | (7 - chunk) << 1 | (last ? 1 : 0));
                _upload.AsSpan(_uploadOffset, chunk).CopyTo(r.AsSpan(1));
                _uploadOffset += chunk;
                if (last) _upload = null;
                Respond(r);
                return;
            }
            case 1: // initiate download
                if (ReadOnly.Contains((index, sub))) { Abort(index, sub, 0x06010002); return; }
                if (!Objects.ContainsKey((index, sub))) { Abort(index, sub, 0x06020000); return; }
                if ((cs & 0x02) != 0)
                {
                    var length = (cs & 0x01) != 0 ? 4 - (cs >> 2 & 3) : 4;
                    Objects[(index, sub)] = request[4..(4 + length)];
                }
                else
                    _download = (index, sub, [], (int)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(4)));

                Respond(Frame(0x60, index, sub));
                return;
            case 0: // download segment
            {
                if (_download is not { } d) { Abort(0, 0, 0x05040001); return; }
                var toggle = cs >> 4 & 1;
                var unused = cs >> 1 & 7;
                d.Data.AddRange(request.AsSpan(1, 7 - unused).ToArray());
                if ((cs & 1) != 0)
                {
                    Objects[(d.Index, d.Sub)] = d.Data.ToArray();
                    _download = null;
                }

                Respond([(byte)(0x20 | toggle << 4), 0, 0, 0, 0, 0, 0, 0]);
                return;
            }
            case 4: // abort from the client
                _upload = null;
                _download = null;
                return;
        }
    }

    private static byte[] Frame(byte cs, ushort index, byte sub)
    {
        var r = new byte[8];
        r[0] = cs;
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(1), index);
        r[3] = sub;
        return r;
    }

    private void Abort(ushort index, byte sub, uint code)
    {
        var r = Frame(0x80, index, sub);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), code);
        Respond(r);
    }

    private void Respond(byte[] data) => bus.Reply((uint)(0x580 + NodeId), data);
}
