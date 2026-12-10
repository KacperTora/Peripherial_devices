using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

class Program
{

    [StructLayout(LayoutKind.Sequential)]
    struct SCARD_IO_REQUEST { public uint dwProtocol; public uint cbPciLength; }

    [DllImport("winscard.dll")]
    static extern int SCardEstablishContext(uint scope, IntPtr r1, IntPtr r2, out IntPtr context);
    [DllImport("winscard.dll")]
    static extern int SCardReleaseContext(IntPtr context);
    [DllImport("winscard.dll", EntryPoint = "SCardListReadersW", CharSet = CharSet.Unicode)]
    static extern int SCardListReaders(IntPtr context, string groups, [Out] char[] readers, ref uint length);
    [DllImport("winscard.dll", EntryPoint = "SCardConnectW", CharSet = CharSet.Unicode)]
    static extern int SCardConnect(IntPtr context, string reader, uint shareMode, uint protocols, out IntPtr card, out uint activeProtocol);
    [DllImport("winscard.dll")]
    static extern int SCardDisconnect(IntPtr card, uint disposition);
    [DllImport("winscard.dll")]
    static extern int SCardTransmit(IntPtr card, ref SCARD_IO_REQUEST sendPci, byte[] send, uint sendLength,
                                    IntPtr recvPci, [Out] byte[] recv, ref uint recvLength);

    const uint SCOPE_USER = 0, SHARE_SHARED = 2, PROTOCOL_T0 = 1, PROTOCOL_T1 = 2, LEAVE_CARD = 0;

    static IntPtr context, card;
    static uint protocol;

    static void Check(int rc, string function)
    {
        if (rc != 0) throw new Exception(function + " zwróciła błąd 0x" + rc.ToString("X8"));
    }

    static byte[] Transmit(byte[] apdu)
    {
        var pci = new SCARD_IO_REQUEST { dwProtocol = protocol, cbPciLength = 8 };
        byte[] recv = new byte[258];
        uint len = (uint)recv.Length;
        Check(SCardTransmit(card, ref pci, apdu, (uint)apdu.Length, IntPtr.Zero, recv, ref len), "SCardTransmit");
        return recv.Take((int)len).ToArray();
    }

    static byte[] Send(byte[] apdu)
    {
        byte[] r = Transmit(apdu);
        if (r.Length == 2 && r[0] == 0x9F)
            r = Transmit(new byte[] { 0xA0, 0xC0, 0x00, 0x00, r[1] });
        return r;
    }

    static int SW(byte[] r) { return (r[r.Length - 2] << 8) | r[r.Length - 1]; }
    static byte[] Data(byte[] r) { return r.Take(r.Length - 2).ToArray(); }

    static byte[] SelectPath(params int[] path)
    {
        byte[] r = null;
        foreach (int fid in path)
        {
            r = Send(new byte[] { 0xA0, 0xA4, 0x00, 0x00, 0x02, (byte)(fid >> 8), (byte)fid });
            if (SW(r) != 0x9000) { Console.WriteLine("SELECT " + fid.ToString("X4") + " -> " + Hex(r)); return null; }
        }
        return Data(r);
    }

    static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            Check(SCardEstablishContext(SCOPE_USER, IntPtr.Zero, IntPtr.Zero, out context), "SCardEstablishContext");

            uint len = 0;
            int rc = SCardListReaders(context, null, null, ref len);
            if (rc == unchecked((int)0x8010002E)) { Console.WriteLine("Brak podłączonych czytników."); return; }
            Check(rc, "SCardListReaders");
            char[] buf = new char[len];
            Check(SCardListReaders(context, null, buf, ref len), "SCardListReaders");
            string[] readers = new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);

            Console.WriteLine("Podłączone czytniki:");
            for (int i = 0; i < readers.Length; i++) Console.WriteLine("  " + (i + 1) + ". " + readers[i]);

            int n;
            do Console.Write("Wybierz czytnik: ");
            while (!int.TryParse(Console.ReadLine(), out n) || n < 1 || n > readers.Length);

            Check(SCardConnect(context, readers[n - 1], SHARE_SHARED, PROTOCOL_T0 | PROTOCOL_T1, out card, out protocol), "SCardConnect");
            Console.WriteLine("Połączono, protokół T=" + (protocol == PROTOCOL_T0 ? 0 : 1));

            while (true)
            {
                Console.WriteLine("\n1. Wyślij komendę HEX   2. Kontakty   3. SMS-y   0. Koniec");
                string c = Console.ReadLine();
                if (c == "1") SendHex();
                else if (c == "2") ReadContacts();
                else if (c == "3") ReadSms();
                else if (c == "0") break;
            }
        }
        catch (Exception ex) { Console.WriteLine("Błąd: " + ex.Message); }
        finally
        {
            if (card != IntPtr.Zero) SCardDisconnect(card, LEAVE_CARD);
            if (context != IntPtr.Zero) SCardReleaseContext(context);
        }
    }

    static void SendHex()
    {
        Console.Write("APDU (np. A0 A4 00 00 02 3F 00): ");
        string s = (Console.ReadLine() ?? "").Replace(" ", "");
        if (s.Length < 8 || s.Length % 2 != 0) { Console.WriteLine("Podaj co najmniej 4 bajty HEX (CLA INS P1 P2)"); return; }
        byte[] apdu;
        try { apdu = Enumerable.Range(0, s.Length / 2).Select(i => Convert.ToByte(s.Substring(2 * i, 2), 16)).ToArray(); }
        catch { Console.WriteLine("Niepoprawny HEX"); return; }

        byte[] r = Transmit(apdu);
        Console.WriteLine("HEX:     " + Hex(r));
        Console.WriteLine("Znakowo: " + new string(r.Select(b => b >= 0x20 && b < 0x7F ? (char)b : '.').ToArray()));
        byte sw2 = r[r.Length - 1];
        if (r[r.Length - 2] == 0x9F) Console.WriteLine("Karta ma " + sw2 + " B odpowiedzi -> wyślij A0 C0 00 00 " + sw2.ToString("X2"));
    }

    static void ReadContacts()
    {
        byte[] info = SelectPath(0x3F00, 0x7F10, 0x6F3A);
        if (info == null) return;
        int size = (info[2] << 8) | info[3];
        int recLen = info[14];
        int x = recLen - 14;
        Console.WriteLine("Rekordów: " + size / recLen + ", długość rekordu: " + recLen + " B");

        for (int i = 1; i <= size / recLen; i++)
        {
            byte[] r = Transmit(new byte[] { 0xA0, 0xB2, (byte)i, 0x04, (byte)recLen });
            if (SW(r) != 0x9000) { Console.WriteLine("Rekord " + i + ": " + Hex(r) + (SW(r) == 0x9804 ? " (wymagany PIN1)" : "")); return; }
            byte[] rec = Data(r);
            if (rec.All(b => b == 0xFF)) continue;

            string name = DecodeName(rec, x);
            string number = "";
            int numLen = rec[x];
            if (numLen != 0xFF && numLen >= 2)
                number = (rec[x + 1] == 0x91 ? "+" : "") + Bcd(rec, x + 2, Math.Min(numLen - 1, 10));
            Console.WriteLine(i.ToString().PadLeft(3) + ". " + name.PadRight(20) + number);
        }
    }

    static void ReadSms()
    {
        byte[] info = SelectPath(0x3F00, 0x7F10, 0x6F3C);
        if (info == null) return;
        int size = (info[2] << 8) | info[3], recLen = info[14];
        Console.WriteLine("Miejsc na SMS: " + size / recLen);

        for (int i = 1; i <= size / recLen; i++)
        {
            byte[] r = Transmit(new byte[] { 0xA0, 0xB2, (byte)i, 0x04, (byte)recLen });
            if (SW(r) != 0x9000) { Console.WriteLine("Rekord " + i + ": " + Hex(r) + (SW(r) == 0x9804 ? " (wymagany PIN1)" : "")); return; }
            byte[] rec = Data(r);
            if ((rec[0] & 0x01) == 0) continue;
            try { PrintSms(i, rec); }
            catch { Console.WriteLine("SMS " + i + ": nie udało się zdekodować PDU"); }
        }
    }

    static void PrintSms(int no, byte[] rec)
    {
        int status = rec[0];
        byte[] p = rec.Skip(1).ToArray();
        int i = 0;
        bool sent = (status & 0x04) != 0;

        Console.WriteLine("\n--- SMS w rekordzie " + no + " ---");
        Console.WriteLine("Status:   " + status.ToString("X2") + (status == 1 ? " odebrany, przeczytany" : status == 3 ? " odebrany, nieprzeczytany" : status == 5 ? " wysłany" : " do wysłania"));

        int smscLen = p[i++];
        if (smscLen > 0) Console.WriteLine("SMSC:     " + (p[i] == 0x91 ? "+" : "") + Bcd(p, i + 1, smscLen - 1));
        i += smscLen;

        int fo = p[i++];
        bool udhi = (fo & 0x40) != 0;
        Console.WriteLine("Typ:      " + (sent ? "SMS-SUBMIT" : "SMS-DELIVER") + ", pierwszy oktet " + fo.ToString("X2"));
        if (sent) i++;

        int digits = p[i++], ton = p[i++];
        string addr = (ton & 0x70) == 0x50
            ? Gsm7(p, i, digits * 4 / 7, 0)
            : (ton == 0x91 ? "+" : "") + Bcd(p, i, (digits + 1) / 2);
        i += (digits + 1) / 2;
        Console.WriteLine((sent ? "Do:       " : "Od:       ") + addr);

        int pid = p[i++], dcs = p[i++];
        Console.WriteLine("PID/DCS:  " + pid.ToString("X2") + " / " + dcs.ToString("X2") + ((dcs & 0x0C) == 0x08 ? " (UCS2)" : " (GSM-7)"));

        if (!sent)
        {
            Console.WriteLine("Czas:     " + string.Format("20{0}-{1}-{2} {3}:{4}:{5}",
                Bcd(p, i, 1), Bcd(p, i + 1, 1), Bcd(p, i + 2, 1), Bcd(p, i + 3, 1), Bcd(p, i + 4, 1), Bcd(p, i + 5, 1)));
            i += 7;
        }
        else
        {
            int vpf = (fo >> 3) & 3;
            i += vpf == 2 ? 1 : vpf == 0 ? 0 : 7;
        }

        int udl = p[i++];
        int udhLen = udhi ? p[i] + 1 : 0;
        if (udhi) Console.WriteLine("UDH:      " + Hex(p.Skip(i).Take(udhLen).ToArray()));

        string text;
        if ((dcs & 0x0C) == 0x08)
            text = Encoding.BigEndianUnicode.GetString(p, i + udhLen, udl - udhLen);
        else
            text = Gsm7(p, i, udl, (udhLen * 8 + 6) / 7);
        Console.WriteLine("UDL:      " + udl);
        Console.WriteLine("Treść:    " + text);
        Console.WriteLine("PDU:      " + Hex(p.Reverse().SkipWhile(b => b == 0xFF).Reverse().ToArray()));
    }

    static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", " "); }

    static string Bcd(byte[] b, int off, int len)
    {
        const string digits = "0123456789*#pwe";
        var sb = new StringBuilder();
        for (int i = off; i < off + len; i++)
        {
            if ((b[i] & 0x0F) == 0x0F) break;
            sb.Append(digits[b[i] & 0x0F]);
            if ((b[i] >> 4) == 0x0F) break;
            sb.Append(digits[b[i] >> 4]);
        }
        return sb.ToString();
    }

    const string GsmTable =
        "@£$¥èéùìòÇ\nØø\rÅå" +
        "Δ_ΦΓΛΩΠΨΣΘΞ ÆæßÉ" +
        " !\"#¤%&'()*+,-./0123456789:;<=>?" +
        "¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§" +
        "¿abcdefghijklmnopqrstuvwxyzäöñüà";

    static string Gsm7(byte[] d, int off, int count, int skip)
    {
        var sb = new StringBuilder();
        for (int i = skip; i < count; i++)
        {
            int bit = i * 7, idx = off + bit / 8, shift = bit % 8;
            int v = d[idx] >> shift;
            if (shift > 1) v |= d[idx + 1] << (8 - shift);
            if ((v & 0x7F) == 0x1B) continue;
            sb.Append(GsmTable[v & 0x7F]);
        }
        return sb.ToString();
    }

    static string DecodeName(byte[] rec, int len)
    {
        var sb = new StringBuilder();
        if (rec[0] == 0x80)
        {
            for (int i = 1; i + 1 < len && !(rec[i] == 0xFF && rec[i + 1] == 0xFF); i += 2)
                sb.Append((char)((rec[i] << 8) | rec[i + 1]));
        }
        else if (rec[0] == 0x81)
        {
            int count = rec[1], baseChar = rec[2] << 7;
            for (int i = 3; i < 3 + count && i < len; i++)
                sb.Append(rec[i] >= 0x80 ? (char)(baseChar + (rec[i] & 0x7F)) : GsmTable[rec[i]]);
        }
        else
        {
            for (int i = 0; i < len && rec[i] != 0xFF; i++) sb.Append(GsmTable[rec[i] & 0x7F]);
        }
        return sb.ToString();
    }
}
