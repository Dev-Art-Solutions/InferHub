"""GFPGAN v1.4, for the lip-sync sharpen pass (v3.152.1).

Vendored from GFPGAN (https://github.com/TencentARC/GFPGAN, Apache License 2.0, Copyright (c) 2021 Tencent ARC Lab)
``gfpgan/archs/gfpganv1_clean_arch.py`` and the StyleGAN2 generator it builds on, BasicSR's
``basicsr/archs/stylegan2_clean_arch.py`` (https://github.com/XPixelGroup/BasicSR, Apache License 2.0). The clean
architecture is the one without compiled CUDA extensions, so plain torch runs it. Kept: every module the checkpoint
holds weights for, under the names it holds them. Dropped: weight initialisation (the checkpoint overwrites all of
it), style mixing, truncation, latents returned, the decoder-loading path and the intermediate RGB outputs, none of
which an inference pass reaches.

Licensed under the Apache License, Version 2.0 (the "License"); you may not use this file except in compliance with
the License. You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0. Unless required by
applicable law or agreed to in writing, software distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied. Modified as described above.
"""

import math

import torch
from torch import nn
from torch.nn import functional as F


class NormStyleCode(nn.Module):
    def forward(self, x):
        return x * torch.rsqrt(torch.mean(x**2, dim=1, keepdim=True) + 1e-8)


class ModulatedConv2d(nn.Module):
    def __init__(self, in_channels, out_channels, kernel_size, num_style_feat, demodulate=True, sample_mode=None, eps=1e-8):
        super().__init__()
        self.in_channels = in_channels
        self.out_channels = out_channels
        self.kernel_size = kernel_size
        self.demodulate = demodulate
        self.sample_mode = sample_mode
        self.eps = eps
        self.modulation = nn.Linear(num_style_feat, in_channels, bias=True)
        self.weight = nn.Parameter(torch.zeros(1, out_channels, in_channels, kernel_size, kernel_size))
        self.padding = kernel_size // 2

    def forward(self, x, style):
        b, c, h, w = x.shape
        style = self.modulation(style).view(b, 1, c, 1, 1)
        weight = self.weight * style

        if self.demodulate:
            demod = torch.rsqrt(weight.pow(2).sum([2, 3, 4]) + self.eps)
            weight = weight * demod.view(b, self.out_channels, 1, 1, 1)

        weight = weight.view(b * self.out_channels, c, self.kernel_size, self.kernel_size)

        if self.sample_mode == "upsample":
            x = F.interpolate(x, scale_factor=2, mode="bilinear", align_corners=False)
        elif self.sample_mode == "downsample":
            x = F.interpolate(x, scale_factor=0.5, mode="bilinear", align_corners=False)

        b, c, h, w = x.shape
        x = x.view(1, b * c, h, w)
        out = F.conv2d(x, weight, padding=self.padding, groups=b)
        return out.view(b, self.out_channels, *out.shape[2:4])


class StyleConv(nn.Module):
    def __init__(self, in_channels, out_channels, kernel_size, num_style_feat, demodulate=True, sample_mode=None):
        super().__init__()
        self.modulated_conv = ModulatedConv2d(
            in_channels, out_channels, kernel_size, num_style_feat, demodulate=demodulate, sample_mode=sample_mode
        )
        self.weight = nn.Parameter(torch.zeros(1))  # noise injection
        self.bias = nn.Parameter(torch.zeros(1, out_channels, 1, 1))
        self.activate = nn.LeakyReLU(negative_slope=0.2, inplace=True)

    def forward(self, x, style, noise):
        out = self.modulated_conv(x, style) * 2**0.5
        out = out + self.weight * noise
        out = out + self.bias
        return self.activate(out)


class ToRGB(nn.Module):
    def __init__(self, in_channels, num_style_feat, upsample=True):
        super().__init__()
        self.upsample = upsample
        self.modulated_conv = ModulatedConv2d(in_channels, 3, kernel_size=1, num_style_feat=num_style_feat, demodulate=False)
        self.bias = nn.Parameter(torch.zeros(1, 3, 1, 1))

    def forward(self, x, style, skip=None):
        out = self.modulated_conv(x, style) + self.bias
        if skip is not None:
            if self.upsample:
                skip = F.interpolate(skip, scale_factor=2, mode="bilinear", align_corners=False)
            out = out + skip
        return out


class ConstantInput(nn.Module):
    def __init__(self, num_channel, size):
        super().__init__()
        self.weight = nn.Parameter(torch.zeros(1, num_channel, size, size))

    def forward(self, batch):
        return self.weight.repeat(batch, 1, 1, 1)


class StyleGAN2GeneratorCSFT(nn.Module):
    """The StyleGAN2 decoder with SFT modulation on half its channels, fed one latent per layer."""

    def __init__(self, out_size, num_style_feat=512, num_mlp=8, channel_multiplier=2, narrow=1):
        super().__init__()
        self.num_style_feat = num_style_feat
        layers = [NormStyleCode()]
        for _ in range(num_mlp):
            layers.extend([nn.Linear(num_style_feat, num_style_feat, bias=True), nn.LeakyReLU(negative_slope=0.2, inplace=True)])
        self.style_mlp = nn.Sequential(*layers)

        channels = {
            "4": int(512 * narrow), "8": int(512 * narrow), "16": int(512 * narrow), "32": int(512 * narrow),
            "64": int(256 * channel_multiplier * narrow), "128": int(128 * channel_multiplier * narrow),
            "256": int(64 * channel_multiplier * narrow), "512": int(32 * channel_multiplier * narrow),
            "1024": int(16 * channel_multiplier * narrow),
        }

        self.constant_input = ConstantInput(channels["4"], size=4)
        self.style_conv1 = StyleConv(channels["4"], channels["4"], 3, num_style_feat)
        self.to_rgb1 = ToRGB(channels["4"], num_style_feat, upsample=False)

        self.log_size = int(math.log(out_size, 2))
        self.num_layers = (self.log_size - 2) * 2 + 1
        self.style_convs = nn.ModuleList()
        self.to_rgbs = nn.ModuleList()
        self.noises = nn.Module()

        for index in range(self.num_layers):
            resolution = 2 ** ((index + 5) // 2)
            self.noises.register_buffer(f"noise{index}", torch.zeros(1, 1, resolution, resolution))

        in_channels = channels["4"]
        for i in range(3, self.log_size + 1):
            out_channels = channels[f"{2**i}"]
            self.style_convs.append(StyleConv(in_channels, out_channels, 3, num_style_feat, sample_mode="upsample"))
            self.style_convs.append(StyleConv(out_channels, out_channels, 3, num_style_feat))
            self.to_rgbs.append(ToRGB(out_channels, num_style_feat, upsample=True))
            in_channels = out_channels

    def forward(self, latent, conditions):
        # The checkpoint's stored noise, never fresh noise: a video sharpened frame by frame with new noise each time
        # shimmers, and the stored buffers are what GFPGAN was trained to expect.
        noise = [getattr(self.noises, f"noise{i}") for i in range(self.num_layers)]
        out = self.constant_input(latent.shape[0])
        out = self.style_conv1(out, latent[:, 0], noise[0])
        skip = self.to_rgb1(out, latent[:, 1])

        i = 1
        for conv1, conv2, noise1, noise2, to_rgb in zip(
            self.style_convs[::2], self.style_convs[1::2], noise[1::2], noise[2::2], self.to_rgbs
        ):
            out = conv1(out, latent[:, i], noise1)
            if i < len(conditions):
                same, sft = torch.split(out, int(out.size(1) // 2), dim=1)
                out = torch.cat([same, sft * conditions[i - 1] + conditions[i]], dim=1)
            out = conv2(out, latent[:, i + 1], noise2)
            skip = to_rgb(out, latent[:, i + 2], skip)
            i += 2

        return skip


class ResBlock(nn.Module):
    def __init__(self, in_channels, out_channels, mode="down"):
        super().__init__()
        self.conv1 = nn.Conv2d(in_channels, in_channels, 3, 1, 1)
        self.conv2 = nn.Conv2d(in_channels, out_channels, 3, 1, 1)
        self.skip = nn.Conv2d(in_channels, out_channels, 1, bias=False)
        self.scale_factor = 0.5 if mode == "down" else 2

    def forward(self, x):
        out = F.leaky_relu_(self.conv1(x), negative_slope=0.2)
        out = F.interpolate(out, scale_factor=self.scale_factor, mode="bilinear", align_corners=False)
        out = F.leaky_relu_(self.conv2(out), negative_slope=0.2)
        x = F.interpolate(x, scale_factor=self.scale_factor, mode="bilinear", align_corners=False)
        return out + self.skip(x)


class GFPGANv1Clean(nn.Module):
    """A U-Net over the face, its bottleneck turned into StyleGAN2 latents, its skips into SFT conditions.
    Takes and answers a (b, 3, 512, 512) batch in [-1, 1]."""

    def __init__(self, out_size=512, num_style_feat=512, channel_multiplier=2, num_mlp=8, narrow=1):
        super().__init__()
        self.num_style_feat = num_style_feat
        half = narrow * 0.5
        channels = {
            "4": int(512 * half), "8": int(512 * half), "16": int(512 * half), "32": int(512 * half),
            "64": int(256 * channel_multiplier * half), "128": int(128 * channel_multiplier * half),
            "256": int(64 * channel_multiplier * half), "512": int(32 * channel_multiplier * half),
            "1024": int(16 * channel_multiplier * half),
        }

        self.log_size = int(math.log(out_size, 2))
        self.conv_body_first = nn.Conv2d(3, channels[f"{out_size}"], 1)

        in_channels = channels[f"{out_size}"]
        self.conv_body_down = nn.ModuleList()
        for i in range(self.log_size, 2, -1):
            out_channels = channels[f"{2**(i - 1)}"]
            self.conv_body_down.append(ResBlock(in_channels, out_channels, mode="down"))
            in_channels = out_channels

        self.final_conv = nn.Conv2d(in_channels, channels["4"], 3, 1, 1)

        in_channels = channels["4"]
        self.conv_body_up = nn.ModuleList()
        for i in range(3, self.log_size + 1):
            out_channels = channels[f"{2**i}"]
            self.conv_body_up.append(ResBlock(in_channels, out_channels, mode="up"))
            in_channels = out_channels

        # Held by the checkpoint and used only in training; kept so its state dict loads strictly.
        self.toRGB = nn.ModuleList(nn.Conv2d(channels[f"{2**i}"], 3, 1) for i in range(3, self.log_size + 1))

        self.final_linear = nn.Linear(channels["4"] * 4 * 4, (self.log_size * 2 - 2) * num_style_feat)
        self.stylegan_decoder = StyleGAN2GeneratorCSFT(
            out_size, num_style_feat=num_style_feat, num_mlp=num_mlp, channel_multiplier=channel_multiplier, narrow=narrow
        )

        self.condition_scale = nn.ModuleList()
        self.condition_shift = nn.ModuleList()
        for i in range(3, self.log_size + 1):
            out_channels = channels[f"{2**i}"]
            for conditions in (self.condition_scale, self.condition_shift):
                conditions.append(
                    nn.Sequential(
                        nn.Conv2d(out_channels, out_channels, 3, 1, 1),
                        nn.LeakyReLU(0.2, True),
                        nn.Conv2d(out_channels, out_channels, 3, 1, 1),
                    )
                )

    def forward(self, x):
        feat = F.leaky_relu_(self.conv_body_first(x), negative_slope=0.2)
        skips = []
        for down in self.conv_body_down:
            feat = down(feat)
            skips.insert(0, feat)
        feat = F.leaky_relu_(self.final_conv(feat), negative_slope=0.2)

        latent = self.final_linear(feat.reshape(feat.size(0), -1)).view(feat.size(0), -1, self.num_style_feat)

        conditions = []
        for i, up in enumerate(self.conv_body_up):
            feat = up(feat + skips[i])
            conditions.append(self.condition_scale[i](feat).clone())
            conditions.append(self.condition_shift[i](feat).clone())

        return self.stylegan_decoder(latent, conditions)


def load(path: str, device: str) -> GFPGANv1Clean:
    """The v1.4 checkpoint, read with ``weights_only`` so its pickle can run no code, loaded strictly."""
    state = torch.load(path, map_location="cpu", weights_only=True)
    model = GFPGANv1Clean()
    model.load_state_dict(state.get("params_ema", state), strict=True)
    return model.to(device).eval()
