# Aura Surround: measured directions

`surround-kernels.bin` is derived from the HRTF measurements of a KEMAR dummy head microphone by Bill Gardner and
Keith Martin, MIT Media Lab, 1994.

> This HRTF data is Copyright 1994 by the MIT Media Lab. It is provided without any usage restrictions. [The authors
> ask to be cited] when using this data for research or commercial applications.

Terms and description: <https://sound.media.mit.edu/resources/KEMAR/hrtfdoc.txt>

Changed for Aura TV by `tools/make-surround-kernels.py`: six directions at ear height (0, 30, 45, 90, 110, 150 degrees),
mirrored, divided by the average of all directions, flat in the bass, made minimum phase with the measured time
difference between the ears, and converted to 44.1, 48, 88.2 and 96 kHz. Input: `MIT_KEMAR_normal_pinna.sofa` from
<https://github.com/hoene/libmysofa> (SHA-256 in the script), 44.1 kHz, 512 samples.
