# Shaders

How ApocZ Native turns the game's Xbox 360 shaders into shaders a PC can run. The game's 12 effects contain 310
shaders (155 vertex, 155 pixel). The installer translates each one from the player's own copy of the game,
at install time. The repository holds only the translator, never game shader code.

Code: `src/ApocZ.Installer/Xenos/` (reading and translating shaders) and `src/ApocZ.Installer/Effects/`
(reading and writing effects). `ContentInstaller.cs` sends every effect it finds to `XboxEffectConverter`.

## Background

A **shader** is a small program the graphics card runs for every vertex (a vertex shader) or every pixel (a
pixel shader). An XNA **effect** bundles shaders with everything needed to use them: parameters and their
defaults, techniques made of passes, and the render and sampler states each pass sets. XNA 4.0 stores
effects in Direct3D 9's effect format (`fx_2_0`).

**Xenos** is the Xbox 360's GPU. On the console the effect format is the same, in big-endian byte order, but
the shaders inside are Xenos **microcode**, the chip's native instructions. A Xenos shader has two parts:

- a **control-flow program** of 48-bit instructions: run a block of instructions, conditionally or not; loop;
  jump; call;
- the blocks themselves, made of 96-bit **ALU** (arithmetic) and **fetch** (read a texture or vertex data)
  instructions.

Each ALU instruction carries a vector operation and a scalar operation that run together. Instructions and
whole blocks can be **predicated**: run only if a one-bit predicate register holds a given value. Vertex
shaders read their inputs with explicit fetch instructions.

**SM3** (Shader Model 3) is the PC side: Direct3D 9's `vs_3_0` and `ps_3_0` bytecode, a stream of tokens with
one operation per instruction. It has temporary registers `r0`–`r31`, float constants `c#`, integer and
boolean constants `i#` and `b#`, inputs `v#`, outputs, `if`/`loop` blocks, and a separate set of instructions
for each stage. FNA loads `fx_2_0` effects with SM3 shaders and hands the shaders to **MojoShader**, which
converts them for Vulkan (as SPIR-V), Direct3D 11 or Metal.

So the installer reads each Xbox effect, translates every Xenos shader to SM3, and writes a PC effect around
them. FNA is used unmodified.

## Inputs

Each Xbox shader in an effect is a big-endian container (magic `0x102A1100` for pixel shaders, `0x102A1101`
for vertex shaders) with:

- a **constant table**: the names, register sets and register ranges of the shader's parameters. It becomes the
  SM3 shader's constant table (`CTAB`), which MojoShader and FNA use to bind effect parameters to registers;
- **literal constants** (float and integer values written into the shader);
- for vertex shaders, the **input elements**: which fetch address reads which vertex usage (position, normal,
  texture coordinate and so on);
- the **interpolators**: which values a vertex shader passes to the pixel shader, and in which registers the
  pixel shader receives them; for pixel shaders, the register that holds the pixel position, if any, and which
  outputs (colour targets, depth) the shader writes;
- the microcode: control flow first, then the ALU and fetch instructions.

The instruction layout follows the documentation of the Xenia and XenosRecomp projects; the reader and
translator are an independent implementation.

The game's vertex fetch instructions carry no data formats: XNA's Xbox runtime filled them in at draw time
from the vertex declaration. In SM3 the vertex declaration supplies input formats too, so nothing is lost.

## What the game's shaders use

The `dev-xenos-survey` command (see [developer.md](developer.md)) counts what the game's shaders use; that
decides what the translator has to handle.

| Feature | Count | In SM3 |
|---|---|---|
| Straight-line blocks | 1299 | Instructions in order |
| Predicated ALU instructions | 516 | `ifc` on a float predicate |
| Predicated blocks | 107 | `ifc` on a float predicate |
| Predicated forward jumps | 34 | A "skip" register |
| Predicated loop breaks | 5 | `breakc` |
| Loops (pixel shaders only) | 16 | `loop aL, i#` |
| Indexed constant reads, vertex | 96 | `c[a0.x + n]` (skinning) |
| Indexed constant reads, pixel | 44 | A chain of selects |
| Texture fetches, pixel / vertex | 474 / 183 | `texld` / `texldl` |
| Temporary registers | up to `r31` | Same numbers |

Vertex shaders export a position and up to nine interpolated values; pixel shaders write up to three colour
targets and depth.

## Translation

The translator works on one shader at a time: it reads the container, works out which registers it needs,
writes the constant table and declarations, and then walks the control-flow program, emitting SM3 for each
block.

### Registers and constants

- Temporaries keep their numbers. The translator's own scratch registers go above the shader's highest one,
  and a shader that would need more than 32 isn't translated.
- Constants named in the constant table keep their registers. `vs_3_0` has `c0`–`c255`, `ps_3_0` only
  `c0`–`c223`; Xbox pixel shaders number their literal constants from 256, and a literal that has no room at
  its own number moves to a free register.
- A few helper constants (0, 1, ½, −1, and the values for range-reducing angles) take free registers from the
  top.
- Samplers: a pixel shader's sampler register is its fetch constant number. Vertex texture fetch constant
  16 + *k* becomes vertex sampler *k* (SM3 has four).
- Vertex inputs: one input register per distinct usage; each fetch address maps to its element's register.
  Outputs are declared with their usage, position first.

### Semantics that need care

- **Co-issue.** The vector and scalar halves of an ALU instruction both read their sources before either
  writes. Results go to scratch registers first, then to their destinations.
- **Previous scalar.** Scalar operations can read the previous scalar result, so it's kept in a dedicated
  scratch register.
- **Preloaded inputs.** A Xenos pixel shader finds its interpolated inputs already in temporaries; the SM3
  shader copies each input register there first. The pixel position, if used, comes from `vPos`. Every other
  temporary starts at zero.
- **Export write masks.** When an instruction writes an output, each component takes the vector result, the
  scalar result, a constant 1 (both halves write it), or a constant 0 (neither writes it and a flag says so);
  otherwise it's left alone. Depth takes one component.
- **Comparisons.** `vs_3_0` has `slt`/`sge` but no `cmp`; `ps_3_0` has `cmp` but no `slt`/`sge`. Xenos'
  set-if and conditional-select operations are built from whichever the stage has. Floor and truncation are
  built from `frc`.
- **Indexed constants in pixel shaders.** `ps_3_0` can't index constants by a computed number. The translator
  keeps a float copy of the index and selects the right element of the constant array with a chain of `cmp`
  instructions. Vertex shaders use SM3's own relative addressing.
- **Sine and cosine.** Xenos accepts any angle; SM3's `sincos` needs −π to π, so the angle is range-reduced
  first.
- **Cube maps.** Xenos computes cube-map coordinates with a separate instruction before the fetch; the
  translator remembers the direction and passes it to the fetch.
- **Pixel kills.** Xenos' kill-if operations become `texkill`.
- **Forward jumps.** Compiled if/else code jumps into the "else" part, and the "then" part ends with a jump over
  it. These regions overlap, and nesting SM3 `if`s gets them wrong. Instead, a taken jump writes its target into
  a skip register; every block runs only while that register is clear, and reaching the target clears it.
  Jumps must go forward and stay inside their loop.

Features the game's shaders don't use make the translator give up on that shader (backward jumps, relative
temporary registers, texture fetch offsets and level-of-detail controls, 1D textures, among others). The shader
then gets the placeholder, and the install log says why. All 310 of the game's shaders translate.

### MojoShader and SPIR-V

FNA's Vulkan path compiles SM3 to SPIR-V with MojoShader, and its SPIR-V output has limits the translation is
shaped around:

- It rejects instruction predication.
- Writes to the predicate register in pixel shaders produce invalid SPIR-V, which crashed the AMD driver when
  the pipeline was created.
- `break` does nothing (it branches to its own merge label); `breakc` and `breakp` work.
- Negating a predicate source emits an integer operation on a boolean.

So the translator never touches SM3's predicate register. The Xenos predicate lives in a scratch register as
1.0 or 0.0, branches test it with `ifc`, and predicated loop breaks become `breakc`. During development every
translated shader is checked with a SPIR-V validator.

### Screen-size constants

Some pixel shaders turn the pixel position into a texture coordinate with the console's screen size written in:
1 / (1040, 600) for the G-buffer (soft particles read depth that way) or 1 / (1280, 720) for the back buffer
(screen-space particles read the scene and depth that way). At any other resolution those coordinates run past
the edge, and smoke showed a shrunken copy of the picture cut off along box-shaped edges. The translator
recognises these literals and emits them as uniforms (`ScreenTexel.cs`); a shader that reads the back buffer
also offsets the pixel position by the place where the 1280×720 picture sits in a larger back buffer. At run
time `VirtualScreen` sets them every frame (see [rendering.md](rendering.md)).

## Assembling the effect for FNA

`XboxEffectConverter` takes the effect's interface from the player's copy and replaces only the shaders:

- **Parameters** keep their names, types, defaults and annotations. Every name a translated shader's constant
  table refers to must exist as an effect parameter; if one doesn't, that shader gets the placeholder.
- **Techniques and passes** keep their names and order. Each pass gets its own shader objects, so passes that
  shared one Xbox shader can still get different replacements.
- **Render states** are renumbered from the Xbox's state table to the PC's. The game uses five: depth test,
  depth write, colour write mask, vertex shader and pixel shader. Any other state is dropped and logged.
- **Sampler states** are renumbered the same way, and their values translated: the Xbox and the PC number
  address modes (wrap, mirror, clamp, border) and filters (point, linear, anisotropic) differently.
- **Colour write masks.** On the Xbox, a render target a pixel shader doesn't write keeps its contents; on
  Vulkan it becomes undefined. The props' G-buffer pass writes normal and colour but not depth, which turned to
  garbage and made the lighting pass draw water and fog over props. Every pass now gets an explicit write mask
  per target: targets its shader writes are enabled, the others are disabled.

The Xbox numbering was identified from how each state is used across the game's effects.

A few additions serve the graphics options in [rendering.md](rendering.md):

- **Screen-size parameters.** The uniforms made of screen-size constants become effect parameters whose
  defaults are the original values.
- **Shadow quality.** In the deferred lighting effect (`DirectLight`), the literals that hold the shadow maps'
  sizes, filter offsets and near/far split become effect parameters with the original values as defaults
  (`ShadowConstants.cs`). Each is recognised by all four of its values.
- **Draw distance.** Grass and mesh trees fade out at distances written into their pixel shaders. The
  installer appends copies of those two passes with the fade moved out by 1.5× and 2×, named
  `<pass>@<scale>` (`EffectVariants.cs`). The original passes are untouched, so the Console preset draws
  exactly what the game did.

The result is written as a PC (Windows) XNB effect file in place of the Xbox one.

## Hand-written overrides and the placeholder

Each pass gets its shaders from the first of these that applies:

1. **A hand-written override.** `shaders/<Effect>.json` names an HLSL source file and, for each
   `<Technique>/<Pass>`, a vertex and a pixel entry point. `scripts/build-shaders.sh` compiles them to SM3 with
   `vkd3d-compiler`, and the build copies them next to the runtime. An override replaces the translation for
   that pass, which leaves room to fix or improve a single pass by hand. The repository currently ships none.
2. **The translated Xbox shader.**
3. **The placeholder** (`shaders/_placeholder.hlsl`): a vertex shader that puts every vertex outside the screen,
   so the pass draws nothing, and a magenta pixel shader in case anything gets through. It's used when a shader
   can't be translated or refers to a parameter the effect doesn't declare; the install log says which and why.

For debugging, an install-time switch can draw whole effects as placeholders or tint them in flat identifying
colours; see [developer.md](developer.md).

## At run time

Two shader-related fixes apply when the game sets effect parameters (`EffectParameterHooks`):

- **NaN.** The engine sometimes uploads NaN values (for example when the sun is straight overhead). The Xbox
  GPU followed Direct3D 9's rule that 0 × anything = 0, so they vanished; modern GPUs carry them through, and
  geometry disappeared for whole frames. NaNs are replaced with 0 before upload.
- **Half a pixel.** The lighting pass applies Direct3D 9's half-pixel correction. Modern APIs sample at pixel
  centres, so the correction pushed reads almost a texel off, and the sky beside foliage showed a bright
  speckled fringe at night. The correction is compensated, so reads land where they did on the Xbox.
