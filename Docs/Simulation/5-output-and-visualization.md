# 5. Output and visualization

[← Pressure projection](4-pressure-projection.md) · [Overview](README.md)

This part describes how the simulated fields become the image in the tunnel view: which quantities are shown, relative to what, in which ranges and colors, and how the data gets from the simulation thread to the screen.

## 5.1 Cell values

After the last substep of an update, the face velocities are averaged to the cell centers:

```math
\bar u_{i,j} = \tfrac12\left(u_{i,j} + u_{i+1,j}\right),
\qquad
\bar v_{i,j} = \tfrac12\left(v_{i,j} + v_{i,j+1}\right)
```

Obstacle cells get zero velocity and zero pressure. The body itself is drawn over the field as the exact section polygon, so the staircase of solid cells ([§2.3](2-domain-and-grid.md#23-obstacle-rasterization)) does not show.

## 5.2 Pressure reference

The solver's $\varphi$ is zero at the outlet ([§4.1](4-pressure-projection.md#41-projection)). For display, pressure is measured from the inflow instead:

```math
p_{i,j} = \rho\left(\varphi_{i,j} - \bar\varphi_\text{in}\right)
```

where $\bar\varphi_\text{in}$ is the mean of $\varphi$ over the fluid cells of the first column. Then $p = 0$ means the static pressure of the undisturbed inflow, and $C_p$ has its textbook meaning: 1 at a stagnation point, 0 in undisturbed flow.

The outlet would be the wrong reference, because with a body in the tunnel the pressure falls along it. For steady (or time-averaged) flow between free-slip walls, the momentum balance of the whole tunnel gives, per unit span,

```math
\left(\bar p_\text{in} - \bar p_\text{out}\right) H
\;=\; F_D + \rho\int_0^H \left(u_\text{out}^2 - U^2\right) dy
\;\ge\; F_D
```

where $F_D$ is the drag of the body. The integral is non-negative: the same mass flow leaves the tunnel as enters it, and a non-uniform profile carries more momentum than a uniform one. The pressure drop along the tunnel therefore depends on the body and is at least its drag divided by the tunnel height.

## 5.3 Displayed quantities

The shader computes one of two dimensionless quantities per pixel:

| View | Quantity | Range | White |
|---|---|---|---|
| Pressure | $C_p = \dfrac{p}{\tfrac12\rho U^2}$ | $[-5,\ 1]$ | $C_p = 0$, the inflow pressure |
| Speed | $\lvert\bar{\mathbf u}\rvert\,/\,U$ | $[0,\ 2.5]$ | $1$, the inflow speed |

$\rho$ cancels out, and $U$ is the inflow speed the frame was computed with. Because both views are normalized, a change of $U$ changes how fast the picture evolves, but not its colors ([§1.5](1-physical-model.md#15-similarity)).

The ranges follow from the physics of the flow:

- **Upper pressure limit 1.** $C_p = 1$ at a stagnation point is the highest pressure a steady flow reaches ([§1.4](1-physical-model.md#14-dimensionless-numbers)). Colors above it would go unused.
- **Lower pressure limit −5.** Suction is strongest at sharp edges and behind blunt bodies: plates, boxes, and other typical cross-sections of everyday 3D models. The range reaches deep enough that their wakes do not turn into one saturated color.
- **Speed limit 2.5.** By Bernoulli's equation, it matches the pressure range: $C_p = 1 - 2.5^2 = -5.25 \approx -5$. Both views cover the same flow states.
- Values outside the range take the color at the end of the range.

## 5.4 Color map

The default map is diverging: blue, white, red, with the end colors of Moreland's cool–warm map [[7]](README.md#references). Both views share one editable gradient (`_pressureColors` in the inspector). White marks the undisturbed flow. Blue is below it (suction, or slower than the inflow), and red is above it (overpressure, or faster).

The undisturbed value is not in the middle of either range: $C_p = 0$ lies at 5/6 of $[-5, 1]$, and speed 1 at 0.4 of $[0, 2.5]$. The gradient is therefore baked into a 256 × 1 lookup texture with its two halves stretched separately:

```math
g(t) =
\begin{cases}
\tfrac12\,\dfrac{t}{t_0}, & t < t_0 \\[6pt]
\tfrac12 + \tfrac12\,\dfrac{t - t_0}{1 - t_0}, & t \ge t_0
\end{cases}
```

Here $t \in [0, 1]$ is the position of the value in the range, $t_0$ the position of the undisturbed value, and $g$ the position in the gradient. The blue half covers [minimum, inflow] and the red half [inflow, maximum]. The same color distance therefore stands for different value distances on the two sides of white.

With 256 colors, one color step is 0.023 in $C_p$ and 0.0098 in $\lvert\mathbf u\rvert/U$. The pressure solver's tolerance is set below this step ([§4.5](4-pressure-projection.md#45-stopping-criterion)).

The field texture can be sampled with bilinear filtering, for smooth gradients (on in the scene), or nearest-neighbor, which shows every cell as a square. Only the visible part of the grid is drawn; the margins ([§2.1](2-domain-and-grid.md#21-tunnel-and-margins)) are cropped away by the texture scale and offset.

## 5.5 From simulation to screen

```mermaid
sequenceDiagram
    participant M as Main thread
    participant S as Simulation thread
    participant G as GPU
    M->>S: queue: inflow speed, obstacle mask
    loop every update
        S->>S: apply queued commands
        S->>S: Step(dt): n substeps
        S->>S: pack u, v, p, solid flag
        S->>M: swap buffers, flag new frame
        M->>G: upload field texture
        G->>G: crop margins, Cp or speed, color lookup
    end
```

- **Own thread.** The simulation runs on a background thread, so the main thread (UI, rendering) never waits for a step.
- **Inputs between steps.** A changed inflow speed or a new obstacle mask is queued and applied only between two steps, so a step never sees half-updated data.
- **Double buffering.** The simulation packs its output into a back buffer and swaps it with the ready frame under a lock. Each texel of the 32-bit float RGBA texture holds one cell: R = $\bar u$, G = $\bar v$ (m/s), B = $p$ (Pa), A = solid flag.
- **One frame at a time.** The simulation does not compute a new frame until the main thread has taken the previous one, so it never runs ahead of the display. When the editor is paused or the window loses focus, the simulation pauses too. Combined with the wall-clock time step ([§3.2](3-time-integration.md#32-time-step)), simulated time follows real time as long as the computation keeps up.
