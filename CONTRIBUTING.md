# Contributing

Thank you for helping. Bug reports, measurements on other graphics cards and pull requests are welcome.

## Reporting a problem

Open an [issue](../../issues/new/choose) and include:

- the graphics card, driver and Windows version, as shown in the **System** block of the window,
- the source (browser, player or game) and the settings you used,
- `data/capture/last-session.log` from the program's folder. It holds counters, the graphics card and the display, and no window titles. Check it before you attach it.

## Changing the code

1. Build as described in the [README](README.md#build-from-source).
2. Run the unit tests:

   ```powershell
   .work/dotnet/dotnet.exe test engine/tests/InterpolatIt.Timing.Tests -c Release
   .work/dotnet/dotnet.exe test engine/tests/InterpolatIt.Core.Tests -c Release
   ```

3. Try the change on a real window. `tools/Test-BrowserCapture.ps1` plays a generated clip in a separate Chrome profile and checks the counters.
4. Keep each pull request to one change, and describe what you measured.

Use English for code, comments, commit messages and documentation. Report only numbers you measured, and say when a value is unavailable.

## Models

The model list is `engine/src/InterpolatIt.Core/Inference/rife-models.json`. `tools/convert_rife.py` converts new RIFE versions and records their checksums. A model is listed as available only after it passed a load and inference test.

## License

By contributing you agree that your contribution is released under the [MIT License](LICENSE).
