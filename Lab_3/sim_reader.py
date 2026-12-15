from smartcard.System import readers

GSM = ("@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞ\x1bÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?"
       "¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà")
GSM_EXT = {0x14: "^", 0x28: "{", 0x29: "}", 0x2F: "\\", 0x3C: "[",
           0x3D: "~", 0x3E: "]", 0x40: "|", 0x65: "€"}

conn = None


def hx(b):
    return " ".join(f"{x:02X}" for x in b)


def send(apdu):
    data, sw1, sw2 = conn.transmit(list(apdu))
    return bytes(data), (sw1 << 8) | sw2


def select(fid):
    _, sw = send([0xA0, 0xA4, 0x00, 0x00, 0x02, fid >> 8, fid & 0xFF])
    if sw >> 8 != 0x9F:
        raise Exception(f"SELECT {fid:04X} -> {sw:04X}")
    info, sw = send([0xA0, 0xC0, 0x00, 0x00, sw & 0xFF])
    return info


def ask_record():
    s = input("Numer rekordu (Enter = wszystkie): ").strip()
    return int(s) if s else None


def read_records(ef, only=None):
    select(0x3F00)
    select(0x7F10)
    info = select(ef)
    size = (info[2] << 8) | info[3]
    rec_len = info[14]
    count = size // rec_len
    print(f"Plik {ef:04X}: {count} rekordów po {rec_len} B")

    if only is None:
        numbers = range(1, count + 1)
    elif 1 <= only <= count:
        numbers = [only]
    else:
        raise Exception(f"Nie ma rekordu {only}, plik ma rekordy 1-{count}.")

    records = []
    for i in numbers:
        data, sw = send([0xA0, 0xB2, i, 0x04, rec_len])
        if sw == 0x9804:
            raise Exception("Karta wymaga PIN-u (opcja 4).")
        if sw != 0x9000:
            raise Exception(f"READ RECORD {i} -> {sw:04X}")
        records.append((i, data))
    return records


def send_user_command():
    apdu = bytes.fromhex(input("APDU, np. A0 A4 00 00 02 3F 00: "))
    data, sw = send(apdu)
    print("HEX:  ", hx(data), f"{sw >> 8:02X} {sw & 0xFF:02X}")
    print("ZNAKI:", "".join(chr(b) if 0x20 <= b < 0x7F else "." for b in data))
    if sw >> 8 == 0x9F:
        print(f"Czeka {sw & 0xFF} B odpowiedzi -> wyślij A0 C0 00 00 {sw & 0xFF:02X}")


def verify_pin():
    pin = input("PIN (uwaga: 3 błędne próby blokują kartę): ")
    apdu = [0xA0, 0x20, 0x00, 0x01, 0x08] + [0xFF] * 8
    for k, ch in enumerate(pin[:8]):
        apdu[5 + k] = ord(ch)
    _, sw = send(apdu)
    print("PIN poprawny" if sw == 0x9000 else f"Odpowiedź: {sw:04X}")


def read_contacts():
    rows = read_records(0x6F3A, ask_record())
    for i, rec in rows:
        if all(b == 0xFF for b in rec):
            if len(rows) == 1:
                print(f"{i:3}. (pusty)")
            continue
        x = len(rec) - 14
        name = decode_name(rec[:x])
        length = 0 if rec[x] == 0xFF else rec[x]
        number = phone(rec[x + 1], rec[x + 2: x + 2 + min(length - 1, 10)])
        print(f"{i:3}. {name:20} {number}")


def decode_name(b):
    if b[0] == 0x80:
        n = (len(b) - 1) // 2 * 2
        return b[1:1 + n].decode("utf-16-be").rstrip("\uffff")
    return gsm_text(b.split(b"\xff")[0])


STATUS = {0x01: "odebrany, przeczytany", 0x03: "odebrany, nieprzeczytany",
          0x05: "wysłany", 0x07: "do wysłania"}


def read_sms():
    rows = read_records(0x6F3C, ask_record())
    for i, r in rows:
        if r[0] & 0x01 == 0:
            if len(rows) == 1:
                print(f"--- SMS {i}: pusty ---")
            continue
        print(f"\n--- SMS {i}: {STATUS.get(r[0], hex(r[0]))} ---")
        print("PDU:      ", hx(r[1:].rstrip(b"\xff")))
        decode_pdu(r[1:])


def decode_pdu(p):
    i = 0
    smsc_len = p[i]; i += 1
    if smsc_len > 0:
        print("SMSC:     ", phone(p[i], p[i + 1: i + smsc_len]))
    i += smsc_len

    first = p[i]; i += 1
    submit = first & 0x03 == 0x01
    udhi = first & 0x40 != 0
    if submit:
        i += 1

    digits = p[i]; ton = p[i + 1]; i += 2
    addr = p[i: i + (digits + 1) // 2]
    i += len(addr)
    if ton & 0x70 == 0x50:
        who = gsm_text(unpack7(addr, digits * 4 // 7))
    else:
        who = phone(ton, addr)
    print("Odbiorca: " if submit else "Nadawca:  ", who)

    i += 1
    dcs = p[i]; i += 1
    if not submit:
        print("Data:     ", timestamp(p[i: i + 7]))
        i += 7
    else:
        vpf = (first >> 3) & 0x03
        i += {0: 0, 2: 1}.get(vpf, 7)

    udl = p[i]; i += 1
    ud = p[i:]
    udh = ud[0] + 1 if udhi else 0
    if dcs & 0x0C == 0x08:
        text = ud[udh:udl].decode("utf-16-be")
    elif dcs & 0x0C == 0x04:
        text = ud[udh:udl].decode("latin-1")
    else:
        text = gsm_text(unpack7(ud, udl)[(udh * 8 + 6) // 7:])

    print(f"Kodowanie: DCS={dcs:02X}, długość={udl}")
    print("Treść:    ", text)


def bcd(b):
    digits = "0123456789*#p??"
    out = ""
    for x in b:
        if x & 0x0F == 0x0F:
            break
        out += digits[x & 0x0F]
        if x >> 4 == 0x0F:
            break
        out += digits[x >> 4]
    return out


def phone(ton, b):
    return ("+" if ton == 0x91 else "") + bcd(b)


def timestamp(t):
    d = [bcd([x]) for x in t[:6]]
    q = (t[6] & 0x07) * 10 + (t[6] >> 4)
    sign = "-" if t[6] & 0x08 else "+"
    return f"20{d[0]}-{d[1]}-{d[2]} {d[3]}:{d[4]}:{d[5]} (UTC{sign}{q // 4}:{q % 4 * 15:02})"


def unpack7(d, count):
    res = []
    for n in range(count):
        bit = n * 7
        b, shift = bit // 8, bit % 8
        if b >= len(d):
            break
        v = d[b] >> shift
        if shift > 1 and b + 1 < len(d):
            v |= d[b + 1] << (8 - shift)
        res.append(v & 0x7F)
    return res


def gsm_text(s):
    out, k = "", 0
    while k < len(s):
        if s[k] == 0x1B and k + 1 < len(s):
            k += 1
            out += GSM_EXT.get(s[k], "?")
        else:
            out += GSM[s[k] & 0x7F]
        k += 1
    return out


def main():
    global conn
    lista = readers()
    if not lista:
        print("Brak czytników.")
        return

    print("Dostępne czytniki:")
    for i, r in enumerate(lista, 1):
        print(f"  {i}: {r}")
    nr = int(input("Wybierz czytnik: ")) - 1

    conn = lista[nr].createConnection()
    conn.connect()
    print(f"Połączono z {lista[nr]}, ATR: {hx(conn.getATR())}")

    menu = {"1": send_user_command, "2": read_contacts, "3": read_sms, "4": verify_pin}
    while True:
        wybor = input("\n1 - wyślij komendę (HEX)\n2 - kontakty\n3 - SMS\n4 - podaj PIN\n0 - koniec\n> ")
        if wybor == "0":
            conn.disconnect()
            break
        if wybor in menu:
            try:
                menu[wybor]()
            except Exception as e:
                print("Błąd:", e)


if __name__ == "__main__":
    main()
