using System;
using System.Linq;
using System.Text;
using PCSC;

class Program
{
    static ISCardReader reader;
    static IntPtr pci;

    static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        using var context = ContextFactory.Instance.Establish(SCardScope.System);
        string[] readers = context.GetReaders();
        if (readers == null || readers.Length == 0) { Console.WriteLine("Brak czytników."); return; }

        Console.WriteLine("Dostępne czytniki:");
        for (int i = 0; i < readers.Length; i++) Console.WriteLine($"  {i + 1}: {readers[i]}");
        Console.Write("Wybierz czytnik: ");
        int nr = int.Parse(Console.ReadLine()) - 1;

        reader = new SCardReader(context);
        var rc = reader.Connect(readers[nr], SCardShareMode.Shared, SCardProtocol.Any);
        if (rc != SCardError.Success) { Console.WriteLine("Błąd: " + SCardHelper.StringifyError(rc)); return; }
        pci = SCardPCI.GetPci(reader.ActiveProtocol);
        Console.WriteLine($"Połączono z {readers[nr]}, protokół {reader.ActiveProtocol}");

        while (true)
        {
            Console.WriteLine("\n1 - wyślij komendę (HEX)\n2 - kontakty\n3 - SMS\n4 - podaj PIN\n0 - koniec");
            try
            {
                switch (Console.ReadLine())
                {
                    case "1": SendUserCommand(); break;
                    case "2": ReadContacts(); break;
                    case "3": ReadSms(); break;
                    case "4": VerifyPin(); break;
                    case "0": reader.Disconnect(SCardReaderDisposition.Leave); return;
                }
            }
            catch (Exception e) { Console.WriteLine("Błąd: " + e.Message); }
        }
    }
    static byte[] Send(byte[] apdu)
    {
        byte[] resp = new byte[258];
        var rc = reader.Transmit(pci, apdu, ref resp);
        if (rc != SCardError.Success) throw new Exception("SCardTransmit: " + SCardHelper.StringifyError(rc));
        return resp;
    }

    static int SW(byte[] r) => r[r.Length - 2] << 8 | r[r.Length - 1];

    static byte[] Select(int fid)
    {
        byte[] r = Send(new byte[] { 0xA0, 0xA4, 0x00, 0x00, 0x02, (byte)(fid >> 8), (byte)fid });
        if (r[0] != 0x9F) throw new Exception($"SELECT {fid:X4} -> {Hex(r)}");
        r = Send(new byte[] { 0xA0, 0xC0, 0x00, 0x00, r[1] });
        return r.Take(r.Length - 2).ToArray();
    }

    static byte[][] ReadRecords(int ef)
    {
        Select(0x3F00);
        Select(0x7F10);
        byte[] info = Select(ef);
        int size = info[2] << 8 | info[3];
        int recLen = info[14];
        int count = size / recLen;
        Console.WriteLine($"Plik {ef:X4}: {count} rekordów po {recLen} B");

        var records = new byte[count][];
        for (int i = 1; i <= count; i++)
        {
            byte[] r = Send(new byte[] { 0xA0, 0xB2, (byte)i, 0x04, (byte)recLen });
            if (SW(r) == 0x9804) throw new Exception("Karta wymaga PIN-u (opcja 4).");
            if (SW(r) != 0x9000) throw new Exception($"READ RECORD {i} -> {Hex(r)}");
            records[i - 1] = r.Take(recLen).ToArray();
        }
        return records;
    }

    static void SendUserCommand()
    {
        Console.Write("APDU, np. A0 A4 00 00 02 3F 00: ");
        byte[] apdu = Convert.FromHexString(Console.ReadLine().Replace(" ", ""));
        byte[] r = Send(apdu);
        Console.WriteLine("HEX:   " + Hex(r));
        Console.WriteLine("ZNAKI: " + new string(r.Select(b => b >= 0x20 && b < 0x7F ? (char)b : '.').ToArray()));
        if (r.Length == 2 && r[0] == 0x9F) Console.WriteLine($"Czeka {r[1]} B odpowiedzi -> wyślij A0 C0 00 00 {r[1]:X2}");
    }

    static void VerifyPin()
    {
        Console.Write("PIN (uwaga: 3 błędne próby blokują kartę): ");
        string pin = Console.ReadLine();
        byte[] apdu = { 0xA0, 0x20, 0x00, 0x01, 0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
        for (int k = 0; k < pin.Length && k < 8; k++) apdu[5 + k] = (byte)pin[k];
        byte[] r = Send(apdu);
        Console.WriteLine(SW(r) == 0x9000 ? "PIN poprawny" : "Odpowiedź: " + Hex(r));
    }

    static void ReadContacts()
    {
        var records = ReadRecords(0x6F3A);
        for (int i = 0; i < records.Length; i++)
        {
            byte[] rec = records[i];
            if (rec.All(b => b == 0xFF)) continue;
            int x = rec.Length - 14;
            string name = DecodeName(rec.Take(x).ToArray());
            int len = rec[x] == 0xFF ? 0 : rec[x];
            string number = Number(rec[x + 1], rec.Skip(x + 2).Take(Math.Min(len - 1, 10)).ToArray());
            Console.WriteLine($"{i + 1,3}. {name,-20} {number}");
        }
    }

    static string DecodeName(byte[] b)
    {
        if (b[0] == 0x80)
            return Encoding.BigEndianUnicode.GetString(b, 1, (b.Length - 1) / 2 * 2).TrimEnd('￿');
        return GsmText(b.TakeWhile(c => c != 0xFF).ToArray());
    }

    static void ReadSms()
    {
        var records = ReadRecords(0x6F3C);
        for (int i = 0; i < records.Length; i++)
        {
            byte[] r = records[i];
            if ((r[0] & 0x01) == 0) continue;
            string status = r[0] switch { 0x01 => "odebrany, przeczytany", 0x03 => "odebrany, nieprzeczytany",
                                          0x05 => "wysłany", 0x07 => "do wysłania", _ => $"{r[0]:X2}" };
            int end = Array.FindLastIndex(r, b => b != 0xFF);
            Console.WriteLine($"\n--- SMS {i + 1}: {status} ---");
            Console.WriteLine("PDU:       " + Hex(r.Skip(1).Take(end).ToArray()));
            DecodePdu(r.Skip(1).ToArray());
        }
    }

    static void DecodePdu(byte[] p)
    {
        int i = 0;
        int smscLen = p[i++];
        if (smscLen > 0) Console.WriteLine("SMSC:      " + Number(p[i], p.Skip(i + 1).Take(smscLen - 1).ToArray()));
        i += smscLen;

        byte first = p[i++];
        bool submit = (first & 0x03) == 0x01;
        bool udhi = (first & 0x40) != 0;
        if (submit) i++;

        int digits = p[i++];
        byte ton = p[i++];
        byte[] addr = p.Skip(i).Take((digits + 1) / 2).ToArray();
        i += addr.Length;
        string who = (ton & 0x70) == 0x50
            ? GsmText(Unpack7(addr, digits * 4 / 7))
            : Number(ton, addr);
        Console.WriteLine((submit ? "Odbiorca:  " : "Nadawca:   ") + who);

        i++;
        byte dcs = p[i++];
        if (!submit) { Console.WriteLine("Data:      " + Timestamp(p.Skip(i).Take(7).ToArray())); i += 7; }
        else { int vpf = (first >> 3) & 0x03; i += vpf == 0 ? 0 : vpf == 2 ? 1 : 7; }

        int udl = p[i++];
        byte[] ud = p.Skip(i).ToArray();
        int udh = udhi ? ud[0] + 1 : 0;
        string text;
        if ((dcs & 0x0C) == 0x08)
            text = Encoding.BigEndianUnicode.GetString(ud, udh, udl - udh);
        else if ((dcs & 0x0C) == 0x04)
            text = Encoding.Latin1.GetString(ud, udh, udl - udh);
        else
            text = GsmText(Unpack7(ud, udl).Skip((udh * 8 + 6) / 7).ToArray());

        Console.WriteLine($"Kodowanie: DCS={dcs:X2}, długość={udl}");
        Console.WriteLine("Treść:     " + text);
    }
    
    static string Bcd(byte[] b)
    {
        const string map = "0123456789*#p??";
        var sb = new StringBuilder();
        foreach (byte x in b)
        {
            if ((x & 0x0F) == 0x0F) break; sb.Append(map[x & 0x0F]);
            if ((x >> 4) == 0x0F) break;   sb.Append(map[x >> 4]);
        }
        return sb.ToString();
    }

    static string Number(byte ton, byte[] bcd) => (ton == 0x91 ? "+" : "") + Bcd(bcd);

    static string Timestamp(byte[] t)
    {
        string d(int k) => Bcd(new[] { t[k] });
        int q = (t[6] & 0x07) * 10 + (t[6] >> 4);
        string sign = (t[6] & 0x08) != 0 ? "-" : "+";
        return $"20{d(0)}-{d(1)}-{d(2)} {d(3)}:{d(4)}:{d(5)} (UTC{sign}{q / 4}:{q % 4 * 15:00})";
    }

    static byte[] Unpack7(byte[] d, int count)
    {
        var res = new byte[count];
        for (int n = 0; n < count; n++)
        {
            int bit = n * 7, b = bit / 8, shift = bit % 8;
            if (b >= d.Length) break;
            int v = d[b] >> shift;
            if (shift > 1 && b + 1 < d.Length) v |= d[b + 1] << (8 - shift);
            res[n] = (byte)(v & 0x7F);
        }
        return res;
    }

    const string Gsm = "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞ\u001bÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?" +
                       "¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";

    static string GsmText(byte[] s)
    {
        var sb = new StringBuilder();
        for (int k = 0; k < s.Length; k++)
        {
            if (s[k] == 0x1B && k + 1 < s.Length)
                sb.Append(s[++k] switch { 0x14 => '^', 0x28 => '{', 0x29 => '}', 0x2F => '\\', 0x3C => '[',
                                          0x3D => '~', 0x3E => ']', 0x40 => '|', 0x65 => '€', _ => '?' });
            else
                sb.Append(Gsm[s[k] & 0x7F]);
        }
        return sb.ToString();
    }

    static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", " ");
}
