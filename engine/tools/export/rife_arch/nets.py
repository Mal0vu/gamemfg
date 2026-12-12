# Adapted from Practical-RIFE / vs-rife (MIT). Parameter names must match the published checkpoints.
import torch.nn as nn

from .layers import Head, IFBlock


class IFNet46(nn.Module):
    """RIFE 4.6: four stages (scales 8/4/2/1), no feature encoder, mask is accumulated across stages."""

    version = "4.6"
    scales = (8, 4, 2, 1)
    has_encoder = False
    has_features = False
    multiple = 32

    def __init__(self):
        super().__init__()
        self.block0 = IFBlock(7, c=192, out_channels=6)
        self.block1 = IFBlock(8 + 4, c=128, out_channels=6)
        self.block2 = IFBlock(8 + 4, c=96, out_channels=6)
        self.block3 = IFBlock(8 + 4, c=64, out_channels=6)

    @property
    def blocks(self):
        return [self.block0, self.block1, self.block2, self.block3]


class IFNet425(nn.Module):
    """RIFE 4.25: five stages (scales 16/8/4/2/1), Head encoder, mask replaced per stage, 8-channel feature chain."""

    version = "4.25"
    scales = (16, 8, 4, 2, 1)
    has_encoder = True
    has_features = True
    multiple = 64

    def __init__(self):
        super().__init__()
        self.block0 = IFBlock(7 + 8, c=192, out_channels=13)
        self.block1 = IFBlock(8 + 4 + 8 + 8, c=128, out_channels=13)
        self.block2 = IFBlock(8 + 4 + 8 + 8, c=96, out_channels=13)
        self.block3 = IFBlock(8 + 4 + 8 + 8, c=64, out_channels=13)
        self.block4 = IFBlock(8 + 4 + 8 + 8, c=32, out_channels=13)
        self.encode = Head()

    @property
    def blocks(self):
        return [self.block0, self.block1, self.block2, self.block3, self.block4]


class _Encoded(nn.Module):
    """Shared shape of the later networks: encoder features e per frame, and for `has_features` 8 chained channels."""

    has_encoder = True
    has_features = True
    scales = (8, 4, 2, 1)
    multiple = 64
    widths = ()
    encoded = 4

    def __init__(self):
        super().__init__()
        e, f, out = 2 * self.encoded, 8 if self.has_features else 0, 13 if self.has_features else 6
        for i, c in enumerate(self.widths):
            setattr(self, f"block{i}", IFBlock(7 + e if i == 0 else 8 + 4 + e + f, c=c, out_channels=out))
        self.encode = self.make_encoder()

    def make_encoder(self):
        return Head()

    @property
    def blocks(self):
        return [getattr(self, f"block{i}") for i in range(len(self.widths))]


class IFNet47(_Encoded):
    """RIFE 4.7 and 4.9: the first networks with an encoder (two plain convolutions)."""

    version = "4.7"
    has_features = False
    widths = (192, 128, 96, 64)

    def make_encoder(self):
        return nn.Sequential(nn.Conv2d(3, 16, 3, 2, 1), nn.ConvTranspose2d(16, 4, 4, 2, 1))


class IFNet49(IFNet47):
    version = "4.9"


class IFNet410(_Encoded):
    version = "4.10"
    has_features = False
    widths = (192, 128, 96, 64)
    encoded = 8

    def make_encoder(self):
        return nn.Sequential(
            nn.Conv2d(3, 32, 3, 2, 1), nn.LeakyReLU(0.2, True),
            nn.Conv2d(32, 32, 3, 1, 1), nn.LeakyReLU(0.2, True),
            nn.Conv2d(32, 32, 3, 1, 1), nn.LeakyReLU(0.2, True),
            nn.ConvTranspose2d(32, 8, 4, 2, 1),
        )


class IFNet422(_Encoded):
    version = "4.22"
    widths = (256, 192, 96, 48)
    encoded = 8

    def make_encoder(self):
        return Head(32, 8)


class IFNet422Lite(_Encoded):
    version = "4.22.lite"
    widths = (192, 128, 64, 32)


class IFNet425Lite(_Encoded):
    """Starts at 1/32 of the size, and each stage halves twice more: sizes must be multiples of 128."""

    version = "4.25.lite"
    widths = (192, 128, 96, 64, 24)
    scales = (32, 16, 8, 4, 1)
    multiple = 128


class IFNet426(IFNet425):
    version = "4.26"


MODELS = {net.version: net for net in (
    IFNet46, IFNet47, IFNet49, IFNet410, IFNet422, IFNet422Lite, IFNet425, IFNet425Lite, IFNet426)}


def build_net(version: str) -> nn.Module:
    if version not in MODELS:
        raise ValueError(f"unsupported RIFE version {version!r}; available: {sorted(MODELS)}")
    return MODELS[version]()
