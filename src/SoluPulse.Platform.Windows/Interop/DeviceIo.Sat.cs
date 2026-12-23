using System.Buffers.Binary;

namespace SoluPulse.Platform.Windows.Interop;

/// <summary>
/// Lecture SMART à travers un boîtier ou un adaptateur USB : la commande ATA « SMART READ DATA » est
/// enveloppée dans une commande SCSI « ATA PASS-THROUGH (12) » (norme SAT), que la plupart des ponts
/// USB-SATA (JMicron, ASMedia, Realtek…) transmettent au disque. Lecture seule.
/// </summary>
internal static unsafe partial class DeviceIo
{
    private const uint IoctlScsiPassThrough = 0x0004D004;
    private const uint GenericReadWrite = 0xC0000000;
    private const int ScsiPassThroughSize = 56;
    private const int SenseLength = 32;
    private const int SmartDataLength = 512;

    /// <summary>Les 512 octets de données SMART, ou <c>null</c> si le boîtier ne transmet pas la commande.</summary>
    public static byte[]? ReadSmartThroughBridge(int diskNumber)
    {
        using var handle = CreateFile($@"\\.\PhysicalDrive{diskNumber}", GenericReadWrite, ShareReadWrite, 0, OpenExisting, 0, 0);
        if (handle.IsInvalid)
        {
            return null;
        }

        var buffer = new byte[ScsiPassThroughSize + SenseLength + SmartDataLength];
        BuildSmartReadRequest(buffer);
        if (!Control(handle, IoctlScsiPassThrough, buffer, buffer, out _) || buffer[2] != 0)
        {
            return null;
        }

        var data = buffer.AsSpan(ScsiPassThroughSize + SenseLength, SmartDataLength).ToArray();

        // Un pont qui ignore la commande renvoie des zéros : aucune donnée SMART exploitable.
        return data.AsSpan(2, 360).ContainsAnyExcept((byte)0) ? data : null;
    }

    /// <summary>
    /// SCSI_PASS_THROUGH en 64 bits : Length, ScsiStatus, PathId, TargetId, Lun, CdbLength,
    /// SenseInfoLength, DataIn, puis DataTransferLength (12), TimeOutValue (16), DataBufferOffset (24),
    /// SenseInfoOffset (32) et le CDB (36).
    /// </summary>
    internal static void BuildSmartReadRequest(Span<byte> buffer)
    {
        buffer.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, ScsiPassThroughSize);
        buffer[6] = 12;
        buffer[7] = SenseLength;
        buffer[8] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[12..], SmartDataLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[16..], 10);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[24..], ScsiPassThroughSize + SenseLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[32..], ScsiPassThroughSize);

        var cdb = buffer.Slice(36, 12);
        cdb[0] = 0xA1;           // ATA PASS-THROUGH (12)
        cdb[1] = 4 << 1;         // protocole PIO en lecture
        cdb[2] = 0x0E;           // sens disque → hôte, longueur en secteurs dans le compteur
        cdb[3] = 0xD0;           // SMART READ DATA
        cdb[4] = 1;              // un secteur
        cdb[6] = 0x4F;           // signature SMART
        cdb[7] = 0xC2;
        cdb[9] = 0xB0;           // commande SMART
    }
}
