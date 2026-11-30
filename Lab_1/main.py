import datetime
import os
import webbrowser

import pynmea2
import serial

BAUDRATE = 9600
VALID_FIX = {1, 2, 4, 5}


def read_lines(source):
    if os.path.isfile(source):
        with open(source, encoding="ascii", errors="replace") as log_file:
            for line in log_file:
                yield line.strip()
        return

    with serial.Serial(source, BAUDRATE, timeout=1) as ser:
        print(f"Connected to {source}")
        while True:
            yield ser.readline().decode("ascii", errors="replace").strip()


def to_float(value):
    try:
        return float(value)
    except (TypeError, ValueError):
        return None


def utc_to_local(utc_time):
    if utc_time is None:
        return None
    utc_date = datetime.datetime.now(datetime.timezone.utc).date()
    utc_datetime = datetime.datetime.combine(utc_date, utc_time, tzinfo=datetime.timezone.utc)
    return utc_datetime.astimezone().strftime("%H:%M:%S")


def print_gga(msg):
    lat = msg.latitude
    lon = msg.longitude

    height = to_float(msg.altitude)
    height_units = (msg.altitude_units or "m").lower()
    geoid_sep = to_float(msg.geo_sep)
    geoid_sep_units = (msg.geo_sep_units or "m").lower()

    map_url = f"https://www.google.com/maps?q={lat:.6f},{lon:.6f}"

    print(f"Local time: {utc_to_local(msg.timestamp)}")
    print(f"Latitude: {abs(lat):.6f} {msg.lat_dir}")
    print(f"Longitude: {abs(lon):.6f} {msg.lon_dir}")
    print(f"Fix quality: {msg.gps_qual}")

    if height is not None:
        print(f"Orthometric height H: {height} {height_units}")
    else:
        print("Orthometric height H: no data")

    if geoid_sep is not None:
        print(f"Geoid separation N: {geoid_sep} {geoid_sep_units}")
    else:
        print("Geoid separation N: no data")

    if height is not None and geoid_sep is not None:
        print(f"Ellipsoidal height h = H + N: {round(height + geoid_sep, 2)} {height_units}")
    else:
        print("Ellipsoidal height h = H + N: no data")

    print(f"Satellites: {msg.num_sats}")
    print(f"HDOP: {msg.horizontal_dil}")
    print(f"Map: {map_url}")
    print()

    return map_url


def main():
    source = input("Serial port: ").strip()
    map_opened = False

    try:
        for line in read_lines(source):
            if not line.startswith(("$GPGGA", "$GNGGA")):
                continue

            try:
                msg = pynmea2.parse(line, check=True)
            except pynmea2.ParseError:
                continue

            if msg.gps_qual not in VALID_FIX:
                continue

            map_url = print_gga(msg)

            if not map_opened:
                webbrowser.open(map_url)
                map_opened = True

    except serial.SerialException as e:
        print(f"Serial port error: {e}")
    except KeyboardInterrupt:
        print("Stopped")

    input("Press Enter to exit")


if __name__ == "__main__":
    main()
