# 3. Time integration

[← Domain and grid](2-domain-and-grid.md) · [Overview](README.md) · [Next: Pressure projection →](4-pressure-projection.md)

This part describes how the velocity is advanced in time: how a frame is divided into substeps, and the advection and diffusion stages. The pressure stage has its own part.

## 3.1 Operator splitting

The momentum equation combines three effects: advection, viscosity and pressure. Solving them together is hard. Solving them one after another, each with a method suited to it, is simple and stable. One substep of length $\Delta t$ therefore runs three stages in sequence, each starting from the result of the previous one [[1]](README.md#references):

```math
\mathbf u^n \xrightarrow{\ \text{advection}\ } \mathbf u^{\ast} \xrightarrow{\ \text{diffusion}\ } \mathbf u^{\ast\ast} \xrightarrow{\ \text{projection}\ } \mathbf u^{n+1}
```

| Stage | Solves | Method | Section |
|---|---|---|---|
| advection | $\partial_t\mathbf u + (\mathbf u\cdot\nabla)\mathbf u = 0$ | semi-Lagrangian, midpoint backtrace | [§3.3](#33-advection) |
| diffusion | $\partial_t\mathbf u = \nu\nabla^2\mathbf u$ | backward Euler, one Jacobi iteration | [§3.5](#35-viscous-diffusion) |
| projection | $\partial_t\mathbf u = -\nabla\varphi$, $\nabla\cdot\mathbf u = 0$ | Poisson equation, MGPCG | [part 4](4-pressure-projection.md) |

The projection comes last, so every substep ends with a divergence-free velocity. The splitting is first-order accurate in time. In code, one substep is:

```
ApplyBoundary   ← the inflow speed may have changed since the last substep
Advect
ApplyBoundary
Diffuse
ApplyBoundary
Project         ← no ApplyBoundary afterwards, see §2.5
```

## 3.2 Time step

The simulation runs on its own thread ([§5.5](5-output-and-visualization.md#55-from-simulation-to-screen)). Each update advances it by the wall-clock time since the previous update, capped at 0.05 s, and splits that time into $n$ equal substeps:

```math
\Delta t_\text{update} = \min\left(t_\text{elapsed},\ 0.05\ \mathrm{s}\right),
\qquad
n = \left\lceil \frac{U\,\Delta t_\text{update}}{\mathrm{CFL}\cdot\Delta x} \right\rceil,
\qquad
\Delta t = \frac{\Delta t_\text{update}}{n},
\qquad
\mathrm{CFL} = 1
```

Air moving at the inflow speed thus travels at most one cell per substep. In the scene ($U = 5$ m/s, $\Delta x = 6.94$ cm) this means at least 72 substeps per simulated second. At 60 updates per second, each update makes two substeps of 8.3 ms.

Why the Courant number is measured against $U$, and why it is 1:

- **Stability is not the reason.** Semi-Lagrangian advection is stable for any time step ([§3.3](#33-advection)). Near the body the local speed can reach twice the inflow or more, so backtraces there cover two cells or more, which is fine.
- **Speed independence.** With a fixed Courant number relative to $U$, every inflow speed makes the same number of substeps per unit of convective time $tU/\Delta x$. This preserves the similarity of [§1.5](1-physical-model.md#15-similarity). A fixed $\Delta t$ would make slow flows take many small steps and fast flows a few large ones, and the result would depend on $U$.
- **Smaller is not better.** Each substep interpolates the velocity once, and each interpolation smooths it ([§3.4](#34-numerical-viscosity)). More substeps per unit of time mean more smoothing: vortices in the wake weaken, and the cost grows as $1/\mathrm{CFL}$.
- **Larger is risky.** A backtrace longer than a cell can jump over an obstacle one or two cells thick, such as a thin plate or the trailing edge of an airfoil, and pull velocity through it.

The 0.05 s cap bounds the step when the computation cannot keep up, or after a hitch such as the editor freezing for a moment. Simulated time then runs slower than real time instead of the step growing. One side effect: for slow inflow, a capped update fits in a single substep with $\mathrm{CFL} < 1$ (0.72 at $U = 1$ m/s), so very slow flows are slightly more smoothed.

Updates are also spaced at least 1/120 s apart, so a fast simulation does not keep a CPU core fully busy.

## 3.3 Advection

Advection moves the velocity field along itself: $\partial_t\mathbf u + (\mathbf u\cdot\nabla)\mathbf u = 0$. In words, a parcel of air keeps its velocity while it moves. The semi-Lagrangian method [[1]](README.md#references) uses this literally. The new value at a grid point is the old value at the point the air came from, the *departure point* $\mathbf x_d$:

```math
q^{\ast}(\mathbf x) = q^n(\mathbf x_d)
```

Each velocity component is advected on its own faces: $u$ on the $u$ faces, $v$ on the $v$ faces.

**Backtrace.** The departure point is found by stepping back along the flow with the midpoint method (second-order Runge–Kutta):

```math
\mathbf x_\text{mid} = \mathbf x - \tfrac12\Delta t\,\mathbf u^n(\mathbf x),
\qquad
\mathbf x_d = \mathbf x - \Delta t\,\mathbf u^n(\mathbf x_\text{mid})
```

Taking the velocity from the middle of the path follows curved trajectories, around the body and inside vortices, much better than a straight step back with the starting velocity. The starting velocity comes straight from the face for the component stored there. The other component is the average of the four nearest faces, e.g. at a $u$ face:

```math
\bar v_{i,j} = \tfrac14\left(v_{i-1,j} + v_{i,j} + v_{i-1,j+1} + v_{i,j+1}\right)
```

Positions are computed in cell units (displacement $\mathbf u\,\Delta t/\Delta x$), and the departure point is clamped to the domain.

**Interpolation.** $\mathbf u^n(\mathbf x_\text{mid})$ and $q^n(\mathbf x_d)$ are interpolated bilinearly from the four nearest nodes of the component's own lattice:

```math
q(x, y) = (1 - t_y)\big[(1 - t_x)\,q_{00} + t_x\,q_{10}\big] + t_y\big[(1 - t_x)\,q_{01} + t_x\,q_{11}\big]
```

where $t_x, t_y \in [0, 1)$ give the position inside the lattice cell.

**Boundaries.**

- $u$ is sampled only between fluid rows. A point closer to the floor or ceiling takes the value of the nearest fluid row, i.e. $\partial u/\partial y = 0$ at the wall. The walls do not slow the flow down (free-slip).
- If the departure point lies inside the body, the face keeps its previous value. Velocity is never taken from inside a solid.
- Inlet, outlet and blocked faces are skipped; the boundary conditions set them.

**Stability.** Bilinear weights are non-negative and sum to one, so every new value lies between the old values around the departure point. The scheme cannot create new extremes, so it is stable for any $\Delta t$, which suits a real-time simulation. The price is the smoothing described next.

## 3.4 Numerical viscosity

Linear interpolation smooths the field it samples. In 1D, interpolating at a fraction $\alpha$ of the way between two nodes gives

```math
q_\text{interp} = q(x_d) + \tfrac12\,\alpha(1 - \alpha)\,\Delta x^2\,\frac{\partial^2 q}{\partial x^2} + O(\Delta x^3)
```

which is one step of a diffusion equation with the coefficient

```math
\nu_\text{num} \approx \frac{\alpha(1 - \alpha)\,\Delta x^2}{2\,\Delta t}
\;\le\; \frac{\Delta x^2}{8\,\Delta t}
\;=\; \frac{U\,\Delta x}{8\,\mathrm{CFL}}
```

The last step uses $\Delta t = \mathrm{CFL}\cdot\Delta x/U$. The coefficient varies in space: it vanishes where the air travels a whole number of cells per substep and peaks at half a cell. In the scene the upper bound is $U\Delta x/8 \approx 4\cdot10^{-2}$ m²/s, up to three orders of magnitude more than the viscosity of air ($1.5\cdot10^{-5}$ m²/s).

The numerical viscosity, not the physical one, therefore damps the smallest structures and sets the effective Reynolds number:

```math
\mathrm{Re}_\text{eff} = \frac{UD}{\nu_\text{num}} \;\gtrsim\; 8\,\mathrm{CFL}\,\frac{D}{\Delta x}
```

$\mathrm{Re}_\text{eff}$ depends on how many cells the body spans, not on the inflow speed. A body 36 cells tall has an effective Reynolds number of at least a few hundred. A finer grid gives a less viscous, more detailed flow. At a fixed resolution, the same body behaves the same at every speed ([§1.5](1-physical-model.md#15-similarity)).

## 3.5 Viscous diffusion

The viscous term $\partial_t\mathbf u = \nu\nabla^2\mathbf u$ is integrated with the implicit (backward) Euler method, which is stable for any time step. With the 5-point Laplacian, every face value satisfies

```math
(1 + 4a)\,u_{i,j} - a\left(u_{i-1,j} + u_{i+1,j} + u_{i,j-1} + u_{i,j+1}\right) = u^{\ast}_{i,j},
\qquad
a = \frac{\nu\,\Delta t}{\Delta x^2}
```

and the same for $v$. The system is solved with a single Jacobi iteration starting from $u^{\ast}$:

```math
u^{\ast\ast}_{i,j} = \frac{u^{\ast}_{i,j} + a\sum_\text{nb} u^{\ast}_\text{nb}}{1 + 4a}
```

This differs from the exact solution by a term of order $a^2$. With $\Delta t \le \mathrm{CFL}\cdot\Delta x/U$,

```math
a \;\le\; \mathrm{CFL}\,\frac{\nu}{U\,\Delta x} \;=\; \frac{\mathrm{CFL}}{\mathrm{Re}_{\Delta x}}
```

where $\mathrm{Re}_{\Delta x} = U\Delta x/\nu$ is the cell Reynolds number, about $2.3\cdot10^4$ in the scene. So $a \lesssim 4\cdot10^{-5}$, and one iteration is the exact solution for all practical purposes.

**Neighbors.** Blocked faces (walls, body) contribute zero. A $v$ face in the inlet column sees zero on its left; one in the outlet column sees itself on its right (zero gradient). Inlet and outlet $u$ faces are not diffused, because the boundary conditions set them. Since wall faces count as zero, diffusion treats the tunnel walls as no-slip, unlike advection. At this value of $a$ the effect is negligible.

The term stays in the model even though its effect is invisible at the current scale. It is cheap, and it keeps the model physically complete in case the tunnel size or the resolution changes.
