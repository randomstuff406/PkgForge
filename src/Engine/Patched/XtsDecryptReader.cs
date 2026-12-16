// ---------------------------------------------------------------------------------------------
// MODIFIED FILE - part of LibOrbisPkg (LGPL-3.0, Copyright (c) 2018-2020 Maxton and contributors).
// Rewritten copy of PFS/XtsDecryptReader.cs (OpenOrbis/LibOrbisPkg @ 92a4e7f8) made for PkgForge on 2026-12-16.
// The pristine original is in vendor/LibOrbisPkg and is excluded from compilation in favour of
// this copy. Changes: same public surface and same AES-XTS-128 algorithm, but each sector is
// decrypted with one hardware-accelerated ECB call instead of 256 single-block transforms, the
// AES objects are created once per reader instead of once per Read call, and whole runs of
// sectors are read from the source in one call.
// ---------------------------------------------------------------------------------------------
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LibOrbisPkg.Util;

namespace LibOrbisPkg.PFS
{
  /// <summary>
  /// Provides XTS decryption on an IMemoryReader. Safe for concurrent reads.
  /// </summary>
  public class XtsDecryptReader : IMemoryReader
  {
    private readonly byte[] dataKey;
    private readonly byte[] tweakKey;
    /// <summary>Cipher pairs are pooled so that concurrent reads never share an Aes instance.</summary>
    private readonly System.Collections.Concurrent.ConcurrentBag<Ciphers> pool = new System.Collections.Concurrent.ConcurrentBag<Ciphers>();

    private sealed class Ciphers
    {
      public Aes Data;
      public Aes Tweak;
    }

    private Ciphers Rent()
    {
      if (pool.TryTake(out var c)) return c;
      c = new Ciphers { Data = Aes.Create(), Tweak = Aes.Create() };
      c.Data.Key = dataKey;
      c.Tweak.Key = tweakKey;
      return c;
    }
    /// <summary>Size of each XEX sector</summary>
    private readonly uint sectorSize;
    /// <summary>Sector at and after which the encryption is active</summary>
    private readonly uint cryptStartSector;
    private readonly IMemoryReader reader;

    /// <summary>
    /// Creates an AES-XTS-128 reader. Reads will decrypt data.
    /// </summary>
    public XtsDecryptReader(
      IMemoryReader r,
      byte[] dataKey,
      byte[] tweakKey, uint startSector = 16, uint sectorSize = 0x1000)
    {
      if (sectorSize == 0 || sectorSize % 16 != 0)
        throw new ArgumentException("XTS sector size must be a non-zero multiple of 16", nameof(sectorSize));
      cryptStartSector = startSector;
      this.sectorSize = sectorSize;
      if (dataKey == null || dataKey.Length != 16 || tweakKey == null || tweakKey.Length != 16)
        throw new ArgumentException("XTS data and tweak keys must be 16 bytes each");
      this.dataKey = (byte[])dataKey.Clone();
      this.tweakKey = (byte[])tweakKey.Clone();
      reader = r;
    }

    /// <summary>
    /// Decrypts one sector in place. <paramref name="tweaks"/> is scratch space of the same length.
    /// </summary>
    private static void DecryptSector(Ciphers ciphers, Span<byte> sector, Span<byte> tweaks, ulong sectorNum)
    {
      // T0 = E(tweakKey, sectorNum as 128-bit little endian)
      Span<byte> t = stackalloc byte[16];
      t.Clear();
      BinaryPrimitives.WriteUInt64LittleEndian(t, sectorNum);
      ciphers.Tweak.EncryptEcb(t, t, PaddingMode.None);

      ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(t);
      ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(t.Slice(8));
      var tw = MemoryMarshal.Cast<byte, ulong>(tweaks);
      var data = MemoryMarshal.Cast<byte, ulong>(sector);
      if (!BitConverter.IsLittleEndian)
        throw new PlatformNotSupportedException("Big-endian hosts are not supported");
      for (int i = 0; i < tw.Length; i += 2)
      {
        tw[i] = lo;
        tw[i + 1] = hi;
        data[i] ^= lo;
        data[i + 1] ^= hi;
        // Multiply the tweak by alpha in GF(2^128)
        ulong carry = hi >> 63;
        hi = (hi << 1) | (lo >> 63);
        lo <<= 1;
        if (carry != 0) lo ^= 0x87;
      }
      ciphers.Data.DecryptEcb(sector, sector, PaddingMode.None);
      for (int i = 0; i < tw.Length; i++)
        data[i] ^= tw[i];
    }

    public void Read(long position, byte[] buffer, int offset, int count)
    {
      if (count <= 0) return;
      int ss = (int)sectorSize;
      long firstSector = position / ss;
      long lastSector = (position + count - 1) / ss;
      // Work in runs of up to 256 sectors (1 MiB at the default sector size)
      const int MaxRun = 256;
      byte[] run = ArrayPool<byte>.Shared.Rent(MaxRun * ss);
      byte[] tweaks = ArrayPool<byte>.Shared.Rent(ss);
      Ciphers ciphers = Rent();
      try
      {
        long sector = firstSector;
        while (sector <= lastSector)
        {
          int sectors = (int)Math.Min(MaxRun, lastSector - sector + 1);
          int runBytes = sectors * ss;
          reader.Read(sector * ss, run, 0, runBytes);
          for (int i = 0; i < sectors; i++)
          {
            long s = sector + i;
            if (s >= cryptStartSector)
              DecryptSector(ciphers, run.AsSpan(i * ss, ss), tweaks.AsSpan(0, ss), (ulong)s);
          }
          long runStart = sector * ss;
          int from = (int)Math.Max(0, position - runStart);
          int to = (int)Math.Min(runBytes, position + count - runStart);
          Buffer.BlockCopy(run, from, buffer, offset + (int)(runStart + from - position), to - from);
          sector += sectors;
        }
      }
      finally
      {
        pool.Add(ciphers);
        ArrayPool<byte>.Shared.Return(run);
        ArrayPool<byte>.Shared.Return(tweaks);
      }
    }

    public void Dispose()
    {
      // We don't own the IMemoryReader, so only release the ciphers.
      while (pool.TryTake(out var c))
      {
        c.Data.Dispose();
        c.Tweak.Dispose();
      }
    }
  }
}
