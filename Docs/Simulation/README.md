# Flow simulation

How the wind tunnel computes the air flow around a model: the physics it represents, the numerical methods that solve it, and how the result becomes colors on the screen.

The app cuts a 3D model with a plane and places the 2D cross-section in a tunnel 10 m tall. Around it, the app solves the **two-dimensional incompressible Navier–Stokes equations** on a fixed grid of square cells. Each time step follows the *stable fluids* scheme [[1]](#references): semi-Lagrangian advection, implicit viscous diffusion, and a pressure projection solved with a multigrid-preconditioned conjugate gradient method [[4]](#references). The result is shown as a map of the pressure coefficient $C_p$ or of the speed relative to the inflow.

> [!NOTE]
> The simulation is meant for building intuition, not for engineering numbers. It is physically consistent: mass is conserved, pressure follows from the flow, and results scale correctly with speed. But it is two-dimensional, it does not resolve boundary layers and it has no turbulence model. See [Simplifications](1-physical-model.md#18-simplifications).

## Contents

| | Document | What it covers |
|:---:|---|---|
| 1 | [Physical model](1-physical-model.md) | equations, air properties, dimensionless numbers, boundary conditions, what is neglected |
| 2 | [Domain and grid](2-domain-and-grid.md) | tunnel size and margins, staggered grid, obstacle rasterization, boundary conditions on the grid |
| 3 | [Time integration](3-time-integration.md) | substeps, advection, numerical viscosity, viscous diffusion |
| 4 | [Pressure projection](4-pressure-projection.md) | Poisson equation, conjugate gradient, multigrid, stopping criterion |
| 5 | [Output and visualization](5-output-and-visualization.md) | pressure reference, $C_p$ and speed, color maps, threading |

Each part builds on the previous ones. Part 4 is the most mathematical and can be skipped on a first read.

## Overview

```mermaid
flowchart LR
    model["3D model"] -->|"plane cut"| section["2D section<br/>(polygons)"]
    section -->|"rasterize"| mask["solid mask"]
    mask --> step
    subgraph step["one update = n substeps"]
        direction LR
        bc["boundary<br/>conditions"] --> adv["advection"] --> dif["diffusion"] --> proj["pressure<br/>projection"]
    end
    step -->|"u, v, p per cell"| tex["field texture"]
    tex -->|"shader"| screen["Cp or speed map"]
```

Each substep advances the velocity by $\Delta t$ in three stages, with the boundary conditions reapplied between them:

```math
\begin{aligned}
&\text{advection:} && \mathbf u^{\ast}(\mathbf x) = \mathbf u^n(\mathbf x_d), \quad \mathbf x_d \approx \mathbf x - \Delta t\,\mathbf u^n \\
&\text{diffusion:} && \left(I - \nu\,\Delta t\,\nabla^2\right)\mathbf u^{\ast\ast} = \mathbf u^{\ast} \\
&\text{projection:} && \nabla^2\varphi = \frac{\nabla\cdot\mathbf u^{\ast\ast}}{\Delta t}, \quad \mathbf u^{n+1} = \mathbf u^{\ast\ast} - \Delta t\,\nabla\varphi
\end{aligned}
```

## Notation

| Symbol | Meaning | Unit |
|---|---|---|
| $\mathbf u = (u, v)$ | velocity (horizontal, vertical) | m/s |
| $U$ | inflow speed | m/s |
| $p$ | pressure, relative to the inflow | Pa |
| $\varphi = p/\rho$ | kinematic pressure, the unknown of the pressure solver | m²/s² |
| $\rho$, $\nu$ | air density, kinematic viscosity | kg/m³, m²/s |
| $H$ | tunnel height | m |
| $D$ | size of the body across the flow | m |
| $\Delta x$, $\Delta t$ | cell size, substep length | m, s |
| $n_x \times n_y$ | visible grid | cells |
| $N_x \times N_y$ | simulated grid, including the off-screen margins | cells |
| $(i, j)$ | cell column and row, counted from the bottom left | – |
| $C_p$ | pressure coefficient | – |
| CFL | Courant number with respect to $U$ | – |

## Parameters

| Quantity | Value | Defined in |
|---|---|---|
| Tunnel height $H$ | 10 m | `SimulationController.TunnelHeight` |
| Visible grid $n_x \times n_y$ | 256 × 144 in the scene, aspect kept at 16:9 | `SimulationController._simulationGridSize` |
| Cell size $\Delta x = H/n_y$ | 6.94 cm | derived |
| Simulated grid $N_x \times N_y$ | 332 × 146 | derived, see [§2.1](2-domain-and-grid.md#21-tunnel-and-margins) |
| Off-screen margins | inlet 4 cells, outlet $0.5\,H$, walls 1 row | `SimulationController.Margin*` |
| Inflow speed $U$ | 5 m/s by default, at least 0.01 m/s | `SimParams.InflowSpeed` |
| Air density $\rho$ | 1.204 kg/m³ | `FluidSim2D.AirDensity` |
| Air kinematic viscosity $\nu$ | 1.506 · 10⁻⁵ m²/s | `FluidSim2D.AirViscosity` |
| Courant number CFL | 1 | `FluidSim2D.Cfl` |
| Simulated time per update | at most 0.05 s | `FluidSim2D.MaxFrameTime` |
| Interval between updates | at least 1/120 s | `SimulationController.MinStepInterval` |
| Pressure tolerance | 0.01 in units of $C_p$ | `FluidSim2D.PressureTolerance` |
| PCG iteration limit | 50 | `FluidSim2D.MaxPressureIterations` |
| Multigrid smoothing | 2 + 2 red–black Gauss–Seidel sweeps | `Multigrid.SmoothingSweeps` |
| Coarsest multigrid level | 2 × 50 sweeps | `Multigrid.CoarsestSweeps` |
| View ranges | $C_p \in [-5, 1]$, $\lvert\mathbf u\rvert/U \in [0, 2.5]$ | `SimulationController.PressureRange`, `SpeedRange` |

## Code

| File | Role |
|---|---|
| [FluidSim2D.cs](../../Assets/Scripts/Simulation/FluidSim2D.cs) | public API, velocity state, order of stages, boundary conditions, divergence and pressure gradient, export |
| [VelocityTransport.cs](../../Assets/Scripts/Simulation/VelocityTransport.cs) | advection and diffusion as stateless functions |
| [PressureSolver.cs](../../Assets/Scripts/Simulation/PressureSolver.cs) | pressure matrix, MGPCG, pressure kept between substeps |
| [Multigrid.cs](../../Assets/Scripts/Simulation/Multigrid.cs) | multigrid hierarchy and V-cycle |
| [SimParams.cs](../../Assets/Scripts/Simulation/SimParams.cs) | parameters set from the UI (inflow speed) |
| [SimulationController.cs](../../Assets/Scripts/SimulationController.cs) | grid size and margins, simulation thread, texture, color maps |
| [SectionRasterizer.cs](../../Assets/Scripts/SectionRasterizer.cs) | section polygons → solid cells |
| [WindTunnel.shader](../../Assets/Shaders/WindTunnel.shader) | $C_p$ or speed → color |

## References

1. J. Stam, *Stable Fluids*, SIGGRAPH 1999.
2. F. H. Harlow, J. E. Welch, *Numerical calculation of time-dependent viscous incompressible flow of fluid with free surface*, Physics of Fluids 8, 1965.
3. R. Bridson, *Fluid Simulation for Computer Graphics*, 2nd ed., CRC Press, 2015.
4. A. McAdams, E. Sifakis, J. Teran, *A parallel multigrid Poisson solver for fluids simulation on large grids*, Symposium on Computer Animation 2010.
5. A. J. Chorin, *Numerical solution of the Navier–Stokes equations*, Mathematics of Computation 22, 1968.
6. W. Sutherland, *The viscosity of gases and molecular force*, Philosophical Magazine 36, 1893.
7. K. Moreland, *Diverging color maps for scientific visualization*, ISVC 2009.
