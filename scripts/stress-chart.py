#!/usr/bin/env python3
"""
Draws the stress test's headline chart: how old a drone's position is when a viewer sees it, second by second, as the
swarm ramps up. One panel per run (e.g. before and after raising the Lambda limit), on the same scale.

    python scripts/stress-chart.py docs/stress-test/position-age.png "10 Lambdas=docs/stress-test/before"
    python scripts/stress-chart.py out.png "Before=docs/stress-test/before" "After=docs/stress-test/after"

Runs: docs/stress-test/before (10 Lambdas), after (1,000 Lambdas), fixed (1,000 Lambdas, hot index key removed).

Each run folder holds the simulator's timeline.csv. Needs matplotlib.
"""
import csv
import sys

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402

INK, MUTED, GRID = "#1f2328", "#59636e", "#d8dee4"
P50, P95 = "#0969da", "#9cc7f5"
BANDS = ["#f6f8fa", "#ffffff"]


def load(folder):
    rows = list(csv.DictReader(open(f"{folder}/timeline.csv", newline="")))
    t = [int(r["second"]) for r in rows]
    drones = [int(r["drones"]) for r in rows]
    # A second with no flying load-test drone in view has no age sample: leave a gap rather than drawing zero.
    p50 = [float(r["position_age_p50_ms"]) / 1000 or None for r in rows]
    p95 = [float(r["position_age_p95_ms"]) / 1000 or None for r in rows]
    return t, drones, smooth(p50), smooth(p95)


def smooth(xs, k=7):
    """Centred 7-second median over the seconds that have samples, so one slow read doesn't read as a trend and a
    second without a sample doesn't break the line."""
    out = []
    for i in range(len(xs)):
        window = sorted(x for x in xs[max(0, i - k // 2): i + k // 2 + 1] if x is not None)
        out.append(window[len(window) // 2] if window else None)
    return out


def steps(t, drones, p50):
    """(start, end, label) for each stretch with the same number of drones in the air. After landing there are only ages
    to draw if positions were still arriving, i.e. ingest had a backlog."""
    spans, start = [], 0
    for i in range(1, len(t) + 1):
        if i == len(t) or drones[i] != drones[start]:
            if drones[start]:
                label = f"{drones[start]:,}\ndrones"
            else:
                label = "landed,\nstill\ncatching up" if any(p50[start + 10:i]) else "landed,\nno\nbacklog"
            spans.append((t[start], t[i - 1] + 1, label))
            start = i
    return spans


def main():
    out, runs = sys.argv[1], [a.split("=", 1) for a in sys.argv[2:]]
    data = [(name, load(folder)) for name, folder in runs]
    top = max(max(x for x in d[3] if x is not None) for _, d in data) * 1.3

    plt.rcParams.update({"font.family": "DejaVu Sans", "font.size": 10, "text.color": INK, "axes.labelcolor": MUTED,
                         "xtick.color": MUTED, "ytick.color": MUTED, "axes.edgecolor": GRID})
    fig, axes = plt.subplots(1, len(data), figsize=(min(6.4 * len(data), 13.2), 3.8), sharey=True, squeeze=False, dpi=150)
    for ax, (name, (t, drones, p50, p95)) in zip(axes[0], data):
        for i, (a, b, label) in enumerate(steps(t, drones, p50)):
            ax.axvspan(a, b, color=BANDS[i % 2], zorder=0, lw=0)
            ax.text((a + b) / 2, top * 0.97, label, ha="center", va="top", fontsize=8.5, color=MUTED)
        ax.plot(t, p95, color=P95, lw=2, label="p95 (1 in 20 positions is older)")
        ax.plot(t, p50, color=P50, lw=2, label="p50 (typical)")
        ax.set_title(name, loc="left", fontsize=11, fontweight="bold", color=INK)
        ax.set_xlabel("seconds into the run")
        ax.set_xlim(t[0], t[-1] + 1)
        ax.set_ylim(0, top)
        ax.grid(axis="y", color=GRID, lw=0.8)
        ax.set_axisbelow(True)
        for side in ("top", "right"):
            ax.spines[side].set_visible(False)
    axes[0][0].set_ylabel("position age seen by a viewer (s)")
    axes[0][0].legend(loc="upper left", bbox_to_anchor=(0, 0.82), frameon=False, fontsize=8.5)
    fig.tight_layout()
    fig.savefig(out, facecolor="white")
    print(f"Wrote {out}")


if __name__ == "__main__":
    main()
