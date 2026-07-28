#!/usr/bin/env python3
"""
weather.py — NWS forecast via CLI, stdlib-only.
Usage: python weather.py [city] [state] [--periods N]
"""

import sys
import json
import argparse
import urllib.request
import urllib.parse
import urllib.error

USER_AGENT = "JarvisAgent/1.0 (github.com/netbot)"
DIVIDER = "─" * 50


def fetch_json(url: str) -> dict:
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            return json.loads(r.read())
    except urllib.error.HTTPError as e:
        sys.exit(f"✗ HTTP {e.code} from {url}: {e.reason}")
    except urllib.error.URLError as e:
        sys.exit(f"✗ Network error reaching {url}: {e.reason}")


def geocode(city: str, state: str) -> tuple[float, float]:
    """Resolve city/state → (lat, lon) via Nominatim (OSM). No API key needed."""
    query = urllib.parse.urlencode({"q": f"{city}, {state}, USA", "format": "json", "limit": 1})
    url = f"https://nominatim.openstreetmap.org/search?{query}"
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            results = json.loads(r.read())
    except urllib.error.URLError as e:
        sys.exit(f"✗ Geocoding failed: {e.reason}")

    if not results:
        sys.exit(f"✗ Could not find '{city}, {state}'. Check city/state spelling.")

    return float(results[0]["lat"]), float(results[0]["lon"])


def get_forecast(lat: float, lon: float) -> list[dict]:
    """Fetch NWS forecast periods for a lat/lon."""
    points = fetch_json(f"https://api.weather.gov/points/{lat:.4f},{lon:.4f}")

    try:
        forecast_url = points["properties"]["forecast"]
    except KeyError:
        sys.exit("✗ NWS doesn't cover this location (only contiguous US supported).")

    forecast = fetch_json(forecast_url)

    try:
        return forecast["properties"]["periods"]
    except KeyError:
        sys.exit("✗ Unexpected NWS response format.")


def render(period: dict) -> str:
    temp = f"{period['temperature']}°{period['temperatureUnit']}"
    wind = f"{period['windSpeed']} {period['windDirection']}"
    lines = [
        f"  🌡  {temp:<10}  💨 {wind}",
        f"  {period['shortForecast']}",
    ]
    detail = period.get("detailedForecast", "").strip()
    if detail and detail != period["shortForecast"]:
        # Wrap detail at ~70 chars for readability
        words, line, wrapped = detail.split(), "", []
        for w in words:
            if len(line) + len(w) + 1 > 70:
                wrapped.append(f"  {line.rstrip()}")
                line = w + " "
            else:
                line += w + " "
        if line.strip():
            wrapped.append(f"  {line.rstrip()}")
        lines.extend(wrapped)
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(
        description="NWS weather forecast (stdlib only, no API key)."
    )
    parser.add_argument("city", nargs="?", default="Greeneville",
                        help="City name (default: Greeneville)")
    parser.add_argument("state", nargs="?", default="TN",
                        help="State abbreviation (default: TN)")
    parser.add_argument("--periods", "-n", type=int, default=3,
                        metavar="N", help="Number of forecast periods (default: 3)")
    args = parser.parse_args()

    if args.periods < 1:
        sys.exit("✗ --periods must be at least 1.")

    location = f"{args.city}, {args.state}"
    print(f"\n📍 {location}")
    print(f"   Resolving coordinates…", end=" ", flush=True)
    lat, lon = geocode(args.city, args.state)
    print(f"({lat:.4f}, {lon:.4f})")

    print(f"   Fetching NWS forecast…\n")
    periods = get_forecast(lat, lon)

    n = min(args.periods, len(periods))
    for p in periods[:n]:
        print(DIVIDER)
        print(f"  {p['name']}")
        print(DIVIDER)
        print(render(p))
        print()

    print(DIVIDER)


if __name__ == "__main__":
    main()
