# Demo video

[![The sample order opens with version 2 of its form](poster.jpg)](ship-it-dark-demo.mp4)

[ship-it-dark-demo.mp4](ship-it-dark-demo.mp4) (91 seconds, with music) shows version 0.3.1.0 in a Dataverse environment:

1. The manifest declares a feature with two versions, off by default.
2. The feature is off: the sample order opens with its original form.
3. An administrator turns it on: the same order opens with version 1.
4. Saving the feature without an active version is blocked.
5. The feature moves to version 2, and a custom page gets the same answer.
6. The feature is turned off, and the original form is back.

The video is made of screenshots of the live apps, joined with an added cursor, zoom and captions. It is not a continuous recording, and loading times are left out.

[ship-it-dark-music.mp3](ship-it-dark-music.mp3) is the music on its own. It was written for this video and synthesized by `source/music.py`, without samples. Like the rest of the repository, it is under the [MIT license](../../LICENSE).

## Rebuild it

`source/build.sh` writes the video and the music to `source/out`, which Git ignores. It needs Bash, `ffmpeg`, Google Chrome, the Inter and DejaVu Sans Mono fonts, and Python 3 with `numpy`, `scipy`, `opencv-python` and `playwright`.

- Captions and slides are in `source/plates.py`.
- The order, timing, zoom and clicks of the shots are in `source/render.py`.
- If you change the timing, also change `source/music.py`: its sections follow the cuts.
