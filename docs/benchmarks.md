# Benchmark

The **Benchmark** button in the main window measures how a graphics card runs frame generation. Everyone runs the same test with the same settings, so the results of different cards can be compared.

## What it does

1. It opens a test window that plays a built-in test film: a camera pan over a detailed landscape, an object moving across it and fine static detail, at exactly 24 FPS. The window is 1280 × 720 (smaller only on smaller screens) and stays on top until the test ends.
2. It runs frame generation on that window with the normal engine, so it measures what playback gets:
   - first with the engine the app uses for playback (TensorRT on NVIDIA RTX cards when it is installed),
   - then with DirectML, which runs on every DirectX 12 card, for comparison.
3. Each engine runs 4 seconds to settle and is then measured for 15 seconds. The first TensorRT run on a card compiles the network once, which can take a few minutes. Later runs start in seconds.
4. The test window closes and the result is shown.

The settings are fixed: RIFE 4.6, the Balanced inference size (at most 832 × 448), scene detection on. The output rate is the highest fixed rate up to 120 FPS that the display shows evenly (60 on 60 Hz, 72 on 144 Hz, 100 on 200 Hz, 120 on 120 and 240 Hz). Where none fits, such as on 75 or 165 Hz displays, the automatic 2× multiplier is used.

## What the numbers mean

| Column | Meaning |
|---|---|
| AI ms (p95) | Median time the card needs for the AI part of one in-between frame, and the time 95 % of frames stay under. Lower is better. |
| Inference size | The picture size the network runs at. TensorRT and DirectML can round it differently. |
| Room (FPS) | 1000 / AI ms: about how many in-between frames per second the card could compute at this size. |
| Target / Shown | The output rate asked for, and the rate Windows confirmed as shown on the display. |
| Late / Dropped | Frames shown one refresh late, and frames dropped, during the 15 measured seconds. |
| Resyncs | How often the engine had to find the film's rhythm again. |
| GPU load / VRAM | Readings of the NVIDIA driver for the whole card, including other apps. Not available on other cards. |
| Prepared | Seconds until TensorRT was ready. Long only on the first run. |

## Sharing a result

**Share on GitHub…** opens a new issue in your browser with the result filled in. The app sends nothing itself: you see the text, can add notes, and decide whether to submit it with your GitHub account. It contains only the graphics card, driver, VRAM, Windows version, display size and refresh rate, and the measured numbers. **Copy result** puts the same text on the clipboard, for example for Reddit.

Shared results: [issues labelled benchmark](https://github.com/bozsi-debug/AiFrameGenerator/issues?q=label%3Abenchmark).

## Results

| Graphics card | Display | Engine | AI ms (p95) | Inference size | Room (FPS) | Target | Shown | Late | Dropped | GPU load | App |
|---|---|---|---|---|---|---|---|---|---|---|---|
| RTX 2080 SUPER 8 GB, driver 621.47 | 3440 × 1440, 200 Hz | TensorRT | 3.0 (3.2) | 832×448 | 330 | 100 | 100 | 1 | 0 | 33 % | 1.1.0 |
| RTX 2080 SUPER 8 GB, driver 621.47 | 3440 × 1440, 200 Hz | DirectML | 4.9 (5.0) | 768×448 | 205 | 100 | 99.9 | 0 | 2 | 49 % | 1.1.0 |
| RTX 5080 16 GB, driver 621.47 | 2560 × 1440, 144 Hz, HDR | TensorRT | 1.4 (1.6) | 832×448 | 691 | 72 | 62 | 1 | 0 | 15 % | 1.1.1 |
| RTX 5080 16 GB, driver 621.47 | 2560 × 1440, 144 Hz, HDR | DirectML | 1.8 (1.9) | 768×448 | 543 | 72 | 71.7 | 2 | 1 | 15 % | 1.1.1 |

Measured on 2026-12-11 on Windows 11. More cards are added here from shared results ([RTX 5080](https://github.com/bozsi-debug/AiFrameGenerator/issues/2)). The RTX 5080 ran with Windows HDR on, which version 1.1.1 did not handle yet; its TensorRT run showed 62 of 72 FPS although the AI needed only 1.4 ms per frame, so that row is worth measuring again with 1.2.
