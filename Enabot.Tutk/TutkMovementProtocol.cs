using System.Buffers.Binary;

namespace Enabot.Tutk;

internal enum TutkMovementKey { W, A, S, D }

internal sealed record TutkMovementLevels(
    float Forward,
    float Reverse,
    float LeftTurnScale,
    float RightTurnScale)
{
    public static TutkMovementLevels Initial { get; } = new(
        Forward: 1.0f,
        Reverse: 1.0f,
        LeftTurnScale: 1f,
        RightTurnScale: 1f);
}

internal static class TutkMovementProtocol
{
    private const byte GamepadRawMiniMessageId = 202;
    private const byte GamepadRawMiniCrcExtra = 211;
    private const byte CommandMiniMessageId = 200;
    private const byte CommandMiniCrcExtra = 196;

    public static byte[] CreateManualControlFrame(float lx, float ly, float rx, float ry,
        bool singleJoystick = false)
    {
        var payload = new byte[17];
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(0, 4), Normalize(lx));
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(4, 4), Normalize(ly));
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(8, 4), Normalize(rx));
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(12, 4), Normalize(ry));
        // Android uses buttons=0 for a single stick and 1 for dual sticks.
        payload[16] = singleJoystick ? (byte)0 : (byte)1;
        return CreateMavlinkV1Frame(GamepadRawMiniMessageId, payload, GamepadRawMiniCrcExtra);
    }

    public static byte[] CreateMovementActionFrame(int command)
    {
        if (command is not (40154 or 40164 or 40165 or 40166 or 40167 or 40168))
            throw new ArgumentOutOfRangeException(nameof(command), command, "Unknown EBO movement command.");

        // Android's g0.f() factory sets target_system=255 and target_component=1.
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(0, 2), checked((ushort)command));
        payload[2] = 255;
        payload[3] = 1;
        return CreateMavlinkV1Frame(CommandMiniMessageId, payload, CommandMiniCrcExtra);
    }

    public static (float Ly, float Rx) MapAxes(
        int move, int turn, TutkMovementLevels? levels = null)
    {
        if (move is < -1 or > 1 || turn is < -1 or > 1)
            throw new ArgumentOutOfRangeException(nameof(move), "Motion axis must be -1、0 or 1.");
        return ScaleAxes(-move, turn, levels);
    }

    public static (float Ly, float Rx) ScaleAxes(float ly, float rx, TutkMovementLevels? levels = null)
    {
        levels ??= TutkMovementLevels.Initial;
        var forward = ValidateLevel(levels.Forward, nameof(levels.Forward));
        var reverse = ValidateLevel(levels.Reverse, nameof(levels.Reverse));
        var leftTurnScale = ValidateLevel(levels.LeftTurnScale, nameof(levels.LeftTurnScale));
        var rightTurnScale = ValidateLevel(levels.RightTurnScale, nameof(levels.RightTurnScale));

        return (Normalize(ly) * (ly < 0 ? forward : reverse),
            Normalize(rx) * (rx < 0 ? leftTurnScale : rightTurnScale));
    }

    public static (float X, float Y) NormalizeJoystick(float x, float y)
    {
        const float deadZone = 0.08f;
        var distance = MathF.Sqrt(x * x + y * y);
        if (distance <= deadZone) return (0f, 0f);

        var magnitude = (Math.Min(distance, 1f) - deadZone) / (1f - deadZone);
        var factor = magnitude / distance;
        return (x * factor, y * factor);
    }

    private static float ValidateLevel(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0)
            throw new ArgumentOutOfRangeException(name, "Expected finite nonnegative motion.");
        return Math.Clamp(value, 0f, 1.0f);
    }

    private static byte[] CreateMavlinkV1Frame(
        byte messageId, byte[] payload, byte crcExtra)
    {
        var frame = new byte[payload.Length + 8];
        frame[0] = 0xFE;
        frame[1] = (byte)payload.Length;
        frame[2] = 0; // Android's packet objects leave MAVLink sequence at zero.
        frame[3] = 0; // system ID
        frame[4] = 0; // component ID
        frame[5] = messageId;
        Buffer.BlockCopy(payload, 0, frame, 6, payload.Length);

        ushort crc = 0xFFFF;
        for (var index = 1; index < frame.Length - 2; index++)
            crc = Accumulate(frame[index], crc);
        crc = Accumulate(crcExtra, crc);
        frame[^2] = (byte)(crc & 0xFF);
        frame[^1] = (byte)(crc >> 8);
        return frame;
    }

    private static float Normalize(float value)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "Expected finite joystick value.");
        return Math.Clamp(value, -1.0f, 1.0f);
    }

    private static ushort Accumulate(byte value, ushort crc)
    {
        var temporary = (byte)(value ^ (byte)crc);
        temporary ^= (byte)(temporary << 4);
        return (ushort)((crc >> 8) ^ (temporary << 8) ^ (temporary << 3) ^ (temporary >> 4));
    }
}

internal sealed class TutkKeyboardMotionState(TimeProvider? timeProvider = null)
{
    private const float InitialTurnFactor = 0.1f;
    private static readonly TimeSpan TurnRampDuration = TimeSpan.FromMilliseconds(500);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly HashSet<TutkMovementKey> _pressed = new();
    private readonly HashSet<TutkMovementKey> _blockedUntilRelease = new();
    private long _turnStartedAt;

    public bool IsActive
    {
        get
        {
            var axes = GetAxes();
            return axes.Ly != 0 || axes.Rx != 0;
        }
    }

    public bool SetKey(TutkMovementKey key, bool isDown)
    {
        var previousTurn = GetTurn();
        bool changed;
        if (isDown)
            changed = !_blockedUntilRelease.Contains(key) && _pressed.Add(key);
        else
        {
            _blockedUntilRelease.Remove(key);
            changed = _pressed.Remove(key);
        }

        if (changed && key is (TutkMovementKey.A or TutkMovementKey.D) && GetTurn() != previousTurn)
            _turnStartedAt = _timeProvider.GetTimestamp();
        return changed;
    }

    public bool IsPressed(TutkMovementKey key) => _pressed.Contains(key);

    public bool IsBlockedUntilRelease(TutkMovementKey key) => _blockedUntilRelease.Contains(key);

    public (float Ly, float Rx) GetAxes(TutkMovementLevels? levels = null)
    {
        var (move, turn) = GetSemanticAxes();
        var (ly, rx) = TutkMovementProtocol.MapAxes(move, turn, levels);
        if (rx == 0f) return (ly, 0f);

        var progress = Math.Clamp(_timeProvider.GetElapsedTime(_turnStartedAt) / TurnRampDuration, 0d, 1d);
        var factor = progress >= 1d ? 1f : InitialTurnFactor + (1f - InitialTurnFactor) * (float)progress;
        return (ly, rx * factor);
    }

    public (int Move, int Turn) GetSemanticAxes()
    {
        var move = (_pressed.Contains(TutkMovementKey.W) ? 1 : 0) -
                   (_pressed.Contains(TutkMovementKey.S) ? 1 : 0);
        return (move, GetTurn());
    }

    private int GetTurn() => (_pressed.Contains(TutkMovementKey.D) ? 1 : 0) -
                             (_pressed.Contains(TutkMovementKey.A) ? 1 : 0);

    public TutkMovementKey[] GetPressedKeys() => _pressed.Order().ToArray();

    public bool IsTrackedOrSuppressed(TutkMovementKey key) =>
        _pressed.Contains(key) || _blockedUntilRelease.Contains(key);

    public void ClearAndSuppressUntilReleased(IEnumerable<TutkMovementKey> physicallyDown)
    {
        _blockedUntilRelease.UnionWith(_pressed);
        _pressed.Clear();
        _blockedUntilRelease.UnionWith(physicallyDown);
    }

    public void ObservePhysicalKeys(IEnumerable<TutkMovementKey> physicallyDown)
    {
        var down = physicallyDown.ToHashSet();
        _blockedUntilRelease.IntersectWith(down);
    }
}
