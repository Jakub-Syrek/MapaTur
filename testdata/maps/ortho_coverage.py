"""Offline orthophoto masks and resampling. Coordinates are always pixel centres."""
import numpy as np
from scipy import ndimage as ndi


def white_fill(image, *, sk, at_edge=True):
    """Classify a connected codec fringe only if its edge has a large, flat white core."""
    empty = np.zeros(image.shape[:2], bool)
    if sk or (not at_edge and not ((image[..., 0] | image[..., 1] | image[..., 2]) == 0).any()):
        return empty
    low = np.minimum(np.minimum(image[..., 0], image[..., 1]), image[..., 2])
    if not (low == 255).any():
        return empty
    labels, count = ndi.label(low >= 240, np.ones((3, 3), bool))
    border = np.concatenate((labels[0], labels[-1], labels[1:-1, 0], labels[1:-1, -1]))
    area = np.bincount(labels.ravel(), minlength=count+1)
    core = np.bincount(labels[low == 255], minlength=count+1)
    contacts = np.bincount(border, minlength=count+1)
    flat = np.bincount(labels[low >= 252], minlength=count+1)
    accept = ((contacts >= 24) & (core >= 96) & (area >= 256)
              & (core >= .35 * area) & (flat >= .90 * area))
    accept[0] = False
    return accept[labels]


def black_rim(image):
    """Same exact-black seeds, eight neighbours and luma limit as OrthoNodata."""
    seeds = (image[..., 0] | image[..., 1] | image[..., 2]) == 0
    if not seeds.any():
        return seeds
    luma = (image[..., 0].astype(np.int32)*299 + image[..., 1].astype(np.int32)*587
            + image[..., 2].astype(np.int32)*114) // 1000
    return ndi.binary_propagation(seeds, structure=np.ones((3, 3), bool),
                                  mask=(luma <= 16) & (image[..., 3] != 0))


def reduce_fine(mosaic):
    """Mean over covered samples. One real sample suffices for binary output coverage."""
    h, w, _ = mosaic.shape
    alpha = mosaic[..., 3].copy()
    alpha[(mosaic[..., 0] | mosaic[..., 1] | mosaic[..., 2]) == 0] = 0

    def total(channel):
        blocks = channel.reshape(h // 5, 5, w // 5, 5)
        return blocks.sum(1, dtype=np.uint32).sum(2, dtype=np.uint32)

    weight = total(alpha)
    out = np.empty((*weight.shape, 4), np.uint8)
    out[..., 3] = (weight != 0) * 255
    divisor = np.maximum(weight, 1)
    for c in range(3):
        value = total(np.multiply(mosaic[..., c], alpha, dtype=np.uint16))
        out[..., c] = (value + weight // 2) // divisor
    return out


def transition(detail, wms, *, width):
    """Blend registered images at the footprint edge. Supply at least width pixels of halo."""
    valid = detail[..., 3] != 0
    if valid.all():
        return detail.copy()
    # Pixel centres adjacent to a hole must agree with the surrounding campaign.
    dist = ndi.distance_transform_edt(valid).astype(np.float32) - 1
    shared = valid & (wms[..., 3] > 0)

    def ramp(length):
        x = np.clip(dist / length, 0, 1)
        x = x*x*(3 - 2*x)
        return np.where(shared, x, valid.astype(np.float32))

    # Keep edges and fine texture from one flight. Only the low frequency difference
    # persists through the wide exposure ramp, avoiding double roofs and tree crowns.
    slow = ramp(width)
    fast = ramp(min(width, 12))
    window = 2 * min(24, width // 2) + 1
    weight = ndi.uniform_filter(shared.astype(np.float32), size=window)
    out = np.empty_like(detail)
    for c in range(3):
        diff = wms[..., c].astype(np.float32) - detail[..., c]
        tone = ndi.uniform_filter(diff * shared, size=window) / np.maximum(weight, 1e-5)
        colour = detail[..., c] + (1 - fast) * diff + (fast - slow) * tone
        out[..., c] = np.clip(colour + .5, 0, 255).astype(np.uint8)
    out[..., 3] = np.maximum(detail[..., 3], wms[..., 3])
    out[out[..., 3] == 0] = 0
    return out
