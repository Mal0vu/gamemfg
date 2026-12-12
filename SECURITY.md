# Security

Please report security problems privately through [GitHub's private vulnerability reporting](../../security/advisories/new) instead of a public issue.

The program works offline. It contacts the internet in one case only: when you click **Download TensorRT from NVIDIA**. It then downloads `tensorrt_cu12_libs-10.14.1.48` from `pypi.nvidia.com` and checks every extracted file against a SHA-256 value built into the program.
