"""Aggregate Echoes reports. Only --live contacts Cloudflare. No installation IDs are queried."""
import argparse
from datetime import date, datetime, timedelta, timezone
from html import escape
import json
import os
from pathlib import Path
import re
from urllib.request import Request, urlopen

COUNT = "SUM(_sample_interval)"
DATASET = "echoes_gameplay_events"


def queries(days, platform=None, version=None):
    filters = [f"timestamp >= toStartOfDay(NOW()) - INTERVAL '{days}' DAY",
               "timestamp < toStartOfDay(NOW())"]
    if platform:
        filters.append(f"blob2 = '{platform}'")
    if version:
        filters.append(f"blob3 = '{version}'")

    def select(kind, dimensions, measures, extra=""):
        groups = ", ".join(dimensions)
        selected = groups.replace("toStartOfDay(timestamp)", "toStartOfDay(timestamp) AS observed_day")
        return (f"SELECT {selected}, {COUNT} AS events, {measures} FROM {DATASET} "
                f"WHERE blob1 = '{kind}' AND {' AND '.join(filters)} {extra} "
                f"GROUP BY {groups} ORDER BY events DESC LIMIT 5000")

    def percentiles(column):
        return ", ".join(f"quantileExactWeighted({q})({column}, _sample_interval) AS {name}"
                         for q, name in [(0.5, "median_s"), (0.9, "p90_s")])

    return {
        "Return visits": select("daily", ["toStartOfDay(timestamp)", "double3"],
                                "MAX(_sample_interval) AS weight", "AND double3 IN (0, 1, 7)"),
        "First milestones on new saves": select("first", ["blob5"], percentiles("double1") + ", " +
            ", ".join(f"SUM(IF(double1 <= {m * 60}, _sample_interval, 0)) AS by_{m}m" for m in (10, 30, 60))),
        "Quest stages": select("quest", ["blob5", "blob6", "double5"], percentiles("double3") +
            f", SUM(double4 * _sample_interval) / {COUNT} AS mean_outings"),
        "Foreground runs": select("run", ["blob5", "blob6", "blob8", "double13", "double14"],
            f"SUM(double4 * _sample_interval) / {COUNT} AS mean_end_distance, "
            f"SUM(double6 * _sample_interval) / {COUNT} AS mean_kills, "
            "SUM(IF(double13 = 0 AND double5 > 0 AND double4 < double5, _sample_interval, 0)) AS below_base_cap, "
            f"SUM(double12 * _sample_interval) / {COUNT} AS mean_base_yield, "
            "SUM(double10 * _sample_interval) AS echo_kills, SUM(double11 * _sample_interval) AS echo_tasks",
            "AND double9 = 0 AND double14 != 2"),
        "Town bonuses": select("outing", ["blob8"], f"SUM(double3 * _sample_interval) / {COUNT} AS mean_bonus"),
        "Committed background progress": select("background", ["blob5"],
            "SUM(double3 * _sample_interval) AS away_s, SUM(double6 * _sample_interval) AS estimated_s, "
            "SUM(double12 * _sample_interval) AS resources")
    }


def query(sql):
    account = os.environ["CLOUDFLARE_ACCOUNT_ID"]
    if not re.fullmatch("[a-f0-9]{32}", account):
        raise ValueError("Invalid Cloudflare account ID")
    request = Request(f"https://api.cloudflare.com/client/v4/accounts/{account}/analytics_engine/sql",
                      data=sql.encode(), headers={"Authorization": "Bearer " + os.environ["CLOUDFLARE_API_TOKEN"]})
    with urlopen(request, timeout=30) as response:
        return json.load(response)["data"]


def returns(rows, today):
    # Align complete UTC cohorts by their first observed day. The numerator
    # must exclude older installs whose first day falls outside this window.
    counts = {}
    for row in rows:
        day = date.fromisoformat(str(row["observed_day"])[:10])
        age = int(row["double3"])
        counts[day - timedelta(days=age), age] = float(row["events"])
    for age in (1, 7):
        mature = [day for day, n in counts if n == 0 and day + timedelta(days=age) < today]
        base = sum(counts[d, 0] for d in mature)
        returned = sum(counts.get((d, age), 0) for d in mature)
        yield {"day": age, "eligible_installs": base, "returned": returned,
               "estimate": f"{returned / base:.1%}" if base else "Pending"}


LABELS = {"blob5": "Subject", "blob6": "Stage or outcome", "blob8": "Mode", "double5": "Prior stage",
          "double13": "Scaling", "double14": "Start", "events": "Events"}


def render(title, groups):
    yield """<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
    <title>Echoes · Gameplay</title><style>body{font:16px system-ui;background:#101e24;color:#f5edd9;
    max-width:1120px;margin:4em auto;padding:0 1em}h1,h2{color:#f3c976}h2{margin-top:2em}
    section{overflow:auto}table{border-collapse:collapse;width:100%;font-variant-numeric:tabular-nums}
    td,th{text-align:right;padding:.65em;border-bottom:1px solid #305058}th{color:#90d7cc}
    :is(td,th):first-child{text-align:left}p{color:#bcd0d1;line-height:1.5}</style>"""
    yield "<h1>Echoes of Vatheria</h1><p>" + escape(title) + "</p>"
    yield ("<p>Sample-weighted estimates. Return visits count installations since sharing began. "
           "Milestones count events in this window, including saves started earlier. "
           "Quest times measure seconds since the prior observed stage. "
           "Only completed transitions have a duration.</p>")
    for heading, rows in groups.items():
        yield "<h2>" + escape(heading) + "</h2>"
        if not rows:
            yield "<p>No observations</p>"
            continue
        columns = list(rows[0])
        yield "<section><table><tr>" + "".join("<th>" + escape(LABELS.get(k, k.replace("_", " "))) +
                                              "</th>" for k in columns) + "</tr>"
        for row in rows:
            cells = []
            for k in columns:
                value = row[k]
                if k in ("double5", "double13", "double14"):
                    labels = {"double5": ["—", "available", "accepted", "ready", "eligible"],
                              "double13": ["distance", "kills"], "double14": ["departure", "repeat"]}[k]
                    number = int(value)
                    value = labels[number] if 0 <= number < len(labels) else "unknown"
                if isinstance(value, float):
                    value = f"{value:,.2f}".rstrip("0").rstrip(".")
                cells.append("<td>" + escape(str(value)) + "</td>")
            yield "<tr>" + "".join(cells) + "</tr>"
        yield "</table></section>"
    yield "</html>"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--live", action="store_true")
    mode.add_argument("--demo", action="store_true")
    mode.add_argument("--sql", action="store_true")
    parser.add_argument("--days", default=28, type=int, choices=range(1, 90), metavar="1-89")
    parser.add_argument("--platform", choices=["desktop", "android", "ios"])
    parser.add_argument("--version")
    parser.add_argument("--output", type=Path, default=Path("Artifacts/AnalyticsChecks/report.html"))
    args = parser.parse_args()
    if args.version and not re.fullmatch(r"[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}", args.version):
        parser.error("Expected a numeric version such as 1.5.12")
    if args.demo and (args.platform or args.version or args.days != 28):
        parser.error("The demo uses a fixed synthetic sample")
    sql = queries(args.days, args.platform, args.version)
    if args.sql:
        print("\n\n".join(sql.values()))
        return
    today = datetime.now(timezone.utc).date()
    if args.live:
        groups = {k: query(v) for k, v in sql.items()}
        title = f"{args.days} complete UTC days through {today - timedelta(days=1)} · {args.platform or 'All platforms'} · {args.version or 'All versions'}"
        if args.version:
            title += " · Return rates exclude visits on other versions"
    else:
        title = "Synthetic preview · No player data"
        groups = dict(zip(sql, [
            [{"observed_day": str(today - timedelta(days=10-age)), "double3": age, "events": n}
             for age, n in [(0, 100), (1, 45), (7, 18)]],
            [dict(blob5=key, events=n, median_s=t, p90_s=t*2, by_10m=a, by_30m=b, by_60m=n)
             for key, n, t, a, b in [("departure", 90, 66, 90, 90), ("manual_echo", 77, 250, 70, 76),
                                     ("echo_task", 60, 360, 54, 58), ("after_equip", 38, 770, 14, 36)]],
            [dict(blob5="rock_stone", blob6="ready", double5=2, events=40, median_s=420, p90_s=840, mean_outings=2)],
            [dict(blob5="Mines", blob6="reap", blob8="normal", double13=0, double14=1, events=16,
                  mean_end_distance=90, mean_kills=18, below_base_cap=0, mean_base_yield=125, echo_kills=12, echo_tasks=22)],
            [dict(blob8="normal", events=90, mean_bonus=25)],
            [dict(blob5="Woods", events=13, away_s=8400, estimated_s=4600, resources=530)]
        ]))
    groups["Return visits"] = list(returns(groups["Return visits"], today))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text("\n".join(render(title, groups)), encoding="utf-8")


if __name__ == "__main__":
    main()
