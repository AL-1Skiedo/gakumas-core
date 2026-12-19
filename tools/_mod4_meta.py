# -*- coding: utf-8 -*-
"""Generate deterministic .meta for Mod4 shaders + textures (repo md5 convention)."""
import hashlib
from pathlib import Path

ROOT = Path(r'D:\uma\unity-live\project\Assets\LiveRebuild')

def guid_for(rel):
    return hashlib.md5(rel.replace('\\', '/').encode('utf-8')).hexdigest()

FOLDER_META = """fileFormatVersion: 2
guid: {guid}
folderAsset: yes
DefaultImporter:
  externalObjects: {{}}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"""

SHADER_META = """fileFormatVersion: 2
guid: {guid}
ShaderImporter:
  externalObjects: {{}}
  defaultTextures: []
  nonModifiableTextures: []
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"""

# Texture meta: sRGB per blueprint (atlas sRGB=true; MonitorLED sRGB=false)
TEX_META = """fileFormatVersion: 2
guid: {guid}
TextureImporter:
  internalIDToNameTable: []
  externalObjects: {{}}
  serializedVersion: 13
  mipmaps:
    mipMapMode: 0
    enableMipMap: 1
    sRGBTexture: {srgb}
    linearTexture: 0
    fadeOut: 0
    borderMipMap: 0
    mipMapsPreserveCoverage: 0
    alphaTestReferenceValue: 0.5
    mipMapFadeDistanceStart: 1
    mipMapFadeDistanceEnd: 3
  bumpmap:
    convertToNormalMap: 0
    externalNormalMap: 0
    heightScale: 0.25
    normalMapFilter: 0
    flipGreenChannel: 0
  isReadable: 0
  streamingMipmaps: 0
  streamingMipmapsPriority: 0
  vTOnly: 0
  ignoreMipmapLimit: 0
  grayScaleToAlpha: 0
  generateCubemap: 6
  cubemapConvolution: 0
  seamlessCubemap: 0
  textureFormat: 1
  maxTextureSize: 2048
  textureSettings:
    serializedVersion: 2
    filterMode: 1
    aniso: 1
    mipBias: 0
    wrapU: {wrapu}
    wrapV: {wrapv}
    wrapW: 0
  nPOTScale: 1
  lightmap: 0
  compressionQuality: 50
  spriteMode: 0
  spriteExtrude: 1
  spriteMeshType: 1
  alignment: 0
  spritePivot: {{x: 0.5, y: 0.5}}
  spritePixelsToUnits: 100
  spriteBorder: {{x: 0, y: 0, z: 0, w: 0}}
  spriteGenerateFallbackPhysicsShape: 1
  alphaUsage: 1
  alphaIsTransparency: 0
  spriteTessellationDetail: -1
  textureType: 0
  textureShape: 1
  singleChannelComponent: 0
  flipbookRows: 1
  flipbookColumns: 1
  maxTextureSizeSet: 0
  compressionQualitySet: 0
  textureFormatSet: 0
  ignorePngGamma: 0
  applyGammaDecoding: 0
  swizzle: 50462976
  cookieLightType: 0
  platformSettings:
  - serializedVersion: 3
    buildTarget: DefaultTexturePlatform
    maxTextureSize: 2048
    resizeAlgorithm: 0
    textureFormat: -1
    textureCompression: 1
    compressionQuality: 50
    crunchedCompression: 0
    allowsAlphaSplitting: 0
    overridden: 0
    ignorePlatformSupport: 0
    androidETC2FallbackOverride: 0
    forceMaximumCompressionQuality_BC6H_BC7: 0
  - serializedVersion: 3
    buildTarget: Standalone
    maxTextureSize: 2048
    resizeAlgorithm: 0
    textureFormat: -1
    textureCompression: 1
    compressionQuality: 50
    crunchedCompression: 0
    allowsAlphaSplitting: 0
    overridden: 0
    ignorePlatformSupport: 0
    androidETC2FallbackOverride: 0
    forceMaximumCompressionQuality_BC6H_BC7: 0
  spriteSheet:
    serializedVersion: 2
    sprites: []
    outline: []
    physicsShape: []
    bones: []
    spriteID: 
    internalID: 0
    vertices: []
    indices: 
    edges: []
    weights: []
    secondaryTextures: []
    nameFileIdTable: {{}}
  mipmapLimitGroupName: 
  pSDRemoveMatte: 0
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"""

def write(path, content):
    path.write_text(content, encoding='utf-8')
    print('wrote', path.name)

# folders
for folder, rel in (
    (ROOT / '01_Scene' / 'Shaders', '01_Scene/Shaders'),
    (ROOT / '01_Scene' / 'Textures', '01_Scene/Textures'),
):
    m = folder / (folder.name + '.meta')
    if not m.exists():
        write(m, FOLDER_META.format(guid=guid_for(rel)))

# shaders
for name in ('GakumasCanvasMonitor.shader', 'GakumasCanvasEmission.shader', 'GakumasMonitorRepeat.shader'):
    p = ROOT / '01_Scene' / 'Shaders' / name
    rel = '01_Scene/Shaders/' + name
    write(p.with_suffix(p.suffix + '.meta'), SHADER_META.format(guid=guid_for(rel)))

# textures
# atlas: sRGB=true, wrap=Clamp (0)
# MonitorLED: sRGB=false, wrap=Repeat (1)
tex_specs = [
    ('eff_cav_uv_atlas_all-001.png', 1, 0, 0),
    ('MonitorLED.png', 0, 1, 1),
]
for name, srgb, wrapu, wrapv in tex_specs:
    p = ROOT / '01_Scene' / 'Textures' / name
    rel = '01_Scene/Textures/' + name
    write(p.with_suffix(p.suffix + '.meta'),
          TEX_META.format(guid=guid_for(rel), srgb=srgb, wrapu=wrapu, wrapv=wrapv))
