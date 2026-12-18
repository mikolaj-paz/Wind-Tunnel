# 1. Physical model

[← Overview](README.md) · [Next: Domain and grid →](2-domain-and-grid.md)

This part describes *what* is simulated: the equations, the properties of air, the boundary conditions and the simplifications. Parts 2–4 describe how it is solved.

## 1.1 Governing equations

Air in the tunnel is treated as a Newtonian fluid with constant density $\rho$ and constant kinematic viscosity $\nu$. Its velocity $\mathbf u = (u, v)$ and pressure $p$ obey the incompressible Navier–Stokes equations:

```math
\underbrace{\frac{\partial \mathbf u}{\partial t}}_{\text{acceleration}}
+ \underbrace{(\mathbf u\cdot\nabla)\,\mathbf u}_{\text{advection}}
= \underbrace{-\frac{1}{\rho}\nabla p}_{\text{pressure}}
+ \underbrace{\nu\,\nabla^2\mathbf u}_{\text{viscosity}},
\qquad
\underbrace{\nabla\cdot\mathbf u = 0}_{\text{mass conservation}}
```

- **Advection.** The flow carries its own velocity along. This term is nonlinear, and it produces separation, wakes and vortices.
- **Pressure.** In an incompressible fluid, pressure does not come from an equation of state. It takes whatever values keep the flow divergence-free. It is the force that turns the air aside in front of the body instead of letting it pass through ([part 4](4-pressure-projection.md)).
- **Viscosity.** Internal friction, which spreads momentum between neighboring layers of air.
- **Mass conservation.** With constant density, whatever flows into a region must flow out of it.

Since $\rho$ is constant, the solver works with the *kinematic pressure* $\varphi = p/\rho$ (in m²/s²) and multiplies by $\rho$ only for output.

There are no body forces. In a fluid of constant density without a free surface, gravity only adds a hydrostatic term $-\rho g y$ to the pressure and does not change the velocity at all. The displayed pressure is therefore the part that drives the flow. The hydrostatic part is left out: about 118 Pa over the 10 m height, roughly 8 times the dynamic pressure at 5 m/s.

## 1.2 Incompressibility

Air is compressible, but its density changes noticeably only when the flow speed approaches the speed of sound $c$. The relative density change scales with the square of the Mach number:

```math
\frac{\Delta\rho}{\rho} \sim \tfrac12\,\mathrm{Ma}^2,
\qquad
\mathrm{Ma} = \frac{U}{c},
\qquad
c = \sqrt{\gamma R T} \approx 343\ \mathrm{m/s}
```

At the default $U = 5$ m/s, $\mathrm{Ma} \approx 0.015$ and the density changes by about $10^{-4}$. The usual limit of the incompressible model is $\mathrm{Ma} < 0.3$, i.e. $U \lesssim 100$ m/s. The code does not cap the inflow speed, but above that limit the results stop being physical: the model has no compressibility effects and no shock waves.

## 1.3 Air properties

The fluid is dry air at 20 °C (293.15 K) and standard pressure $p_0 = 101\,325$ Pa.

**Density** follows from the ideal gas law, with the specific gas constant of air $R = 287.05$ J/(kg·K):

```math
\rho = \frac{p_0}{R\,T} = \frac{101\,325}{287.05 \cdot 293.15} \approx 1.204\ \mathrm{kg/m^3}
```

**Viscosity** follows from Sutherland's law [[6]](README.md#references), with the reference values for air $\mu_0 = 1.716\cdot10^{-5}$ Pa·s at $T_0 = 273.15$ K and $S = 110.4$ K:

```math
\mu = \mu_0\left(\frac{T}{T_0}\right)^{3/2}\frac{T_0 + S}{T + S} \approx 1.813\cdot10^{-5}\ \mathrm{Pa\cdot s},
\qquad
\nu = \frac{\mu}{\rho} \approx 1.506\cdot10^{-5}\ \mathrm{m^2/s}
```

Temperature is deliberately not a parameter. Density cancels out of both displayed quantities ([§5.3](5-output-and-visualization.md#53-displayed-quantities)). The viscosity changes by less than 20 % between 0 and 50 °C, and it is already orders of magnitude below the numerical viscosity of the grid ([§3.4](3-time-integration.md#34-numerical-viscosity)). A temperature setting would not change anything on the screen.

## 1.4 Dimensionless numbers

The flow around a body of size $D$ (its height across the flow) is characterized by a few dimensionless groups:

| Number | Definition | Meaning |
|---|---|---|
| Reynolds number | $\mathrm{Re} = UD/\nu$ | inertia vs. viscosity |
| Pressure coefficient | $C_p = \dfrac{p - p_\infty}{\tfrac12\rho U^2}$ | pressure relative to the dynamic pressure of the inflow |
| Speed ratio | $\lvert\mathbf u\rvert / U$ | local speed relative to the inflow |
| Convective time | $t^{\ast} = tU/D$ | time measured in body lengths traveled by the inflow |
| Strouhal number | $\mathrm{St} = fD/U$ | vortex-shedding frequency $f$, made dimensionless |
| Blockage ratio | $D/H$ | fraction of the tunnel height taken by the body |

Here $p_\infty$ is the static pressure of the undisturbed inflow, and $\tfrac12\rho U^2$ is the dynamic pressure, 15.05 Pa at 5 m/s.

**Reynolds number.** A body with $D = 2.5$ m (a quarter of the tunnel height) at 5 m/s has $\mathrm{Re} \approx 8\cdot10^5$. Real air at this Reynolds number is turbulent, with boundary layers only a few centimeters thick, about one cell or less. The grid cannot resolve them, and the simulation has no turbulence model. Instead, the *effective* Reynolds number is set by the numerical viscosity of the advection scheme ([§3.4](3-time-integration.md#34-numerical-viscosity)): of order $10^2$–$10^3$ for bodies tens of cells across. In this regime the flow separates behind blunt bodies and sheds a periodic Kármán vortex street (for a circular cylinder from $\mathrm{Re} \approx 47$). Showing these effects is the purpose of the tunnel.

**Bernoulli's equation and $C_p$.** Along a streamline of steady flow where viscosity is negligible,

```math
p + \tfrac12\rho\lvert\mathbf u\rvert^2 = \text{const}
\quad\Longrightarrow\quad
C_p = 1 - \left(\frac{\lvert\mathbf u\rvert}{U}\right)^2
```

so pressure and speed are two views of the same flow:

- $C_p = 1$ at a **stagnation point**, where the flow stops on the front of the body. This is the highest pressure a steady flow can reach.
- $C_p = 0$ where the air moves at the inflow speed.
- $C_p < 0$ (**suction**) wherever the flow speeds up: around the shoulders of a body, over an airfoil, in vortex cores.

In a wake the flow has lost total pressure, so this relation no longer links pressure to speed. That loss is what the body feels as pressure drag.

**Strouhal number.** For a circular cylinder in open air, $\mathrm{St} \approx 0.2$ over a wide range of Reynolds numbers. The shedding period $D/(\mathrm{St}\,U)$ is then 2.5 s for $D = 2.5$ m at 5 m/s. The tunnel walls raise this frequency ([§1.7](#17-blockage)).

## 1.5 Similarity

Rewrite the equations in units of $D$, $U$ and $\rho U^2$: $\mathbf x' = \mathbf x/D$, $\mathbf u' = \mathbf u/U$, $t' = tU/D$, $p' = p/(\rho U^2)$. The only parameter left is $1/\mathrm{Re}$ in front of the viscous term:

```math
\frac{\partial \mathbf u'}{\partial t'} + (\mathbf u'\cdot\nabla')\,\mathbf u' = -\nabla' p' + \frac{1}{\mathrm{Re}}\,\nabla'^2\mathbf u'
```

When the physical viscosity is negligible ([§1.4](#14-dimensionless-numbers)), the solution in these units does not depend on $U$ at all. Doubling the inflow speed gives the same flow, evolving twice as fast, with pressures four times higher. The fields of $C_p$ and $\lvert\mathbf u\rvert/U$ at the same $t^{\ast}$ are identical.

The simulation keeps this property:

- the substep follows from the Courant number with respect to $U$ ([§3.2](3-time-integration.md#32-time-step)), so every inflow speed makes the same steps in units of $tU/\Delta x$,
- the numerical viscosity scales with $U\Delta x$, so the effective Reynolds number does not depend on $U$ ([§3.4](3-time-integration.md#34-numerical-viscosity)),
- the pressure tolerance is set in units of $C_p$ ([§4.5](4-pressure-projection.md#45-stopping-criterion)),
- both views are normalized by $U$ ([§5.3](5-output-and-visualization.md#53-displayed-quantities)).

Changing $U$ therefore changes how fast the picture evolves and the absolute values in Pa and m/s, but not the colors. The exceptions are the rounding of the number of substeps and, for slow inflow, the cap on simulated time per update ([§3.2](3-time-integration.md#32-time-step)).

## 1.6 Boundary conditions

```
                      ceiling: impermeable, free-slip
          ┌──────────────────────────────────────────────────────┐
  ─────►  │                                                      │  ─────►
  u = U   │               ▄██████▄                               │  outlet:
  ─────►  │              ██████████    body: impermeable         │  p fixed
  uniform │               ▀██████▀                               │  ─────►
  ─────►  │                                                      │
          └──────────────────────────────────────────────────────┘
                       floor: impermeable, free-slip
```

| Boundary | Condition | Physical meaning |
|---|---|---|
| Inlet (left) | $u = U$ over the whole height | undisturbed air entering the test section, as behind the contraction of a real tunnel |
| Outlet (right) | fixed pressure, $\partial u/\partial x = 0$ | open exit where the air leaves freely. It lies half a tunnel height beyond the visible area, so this artificial condition does not distort the wake on screen |
| Floor and ceiling | $\mathbf u\cdot\mathbf n = 0$, no friction (free-slip) | smooth walls without a boundary layer. This resembles the moving-belt floor of automotive tunnels, which moves with the air so that no boundary layer grows on it |
| Body | $\mathbf u\cdot\mathbf n = 0$ | impermeable. The tangential velocity is not prescribed explicitly ([§2.5](2-domain-and-grid.md#25-boundary-conditions-on-the-grid)) |

The body may touch the floor, e.g. a car model placed on the ground. An empty tunnel carries a perfectly uniform flow at constant pressure: nothing in it slows the air down.

## 1.7 Blockage

The tunnel has walls, so the air displaced by the body cannot spread sideways as it would in open air. By mass conservation, the mean speed in the gap beside a body of height $D$ is

```math
\bar u_\text{gap} = \frac{U}{1 - D/H}
```

e.g. $1.33\,U$ for $D/H = 25\,\%$. Faster flow around the body means stronger suction, higher drag and faster vortex shedding than the same body would see in open air. Real wind tunnels correct their measurements for this effect; the simulation shows the uncorrected tunnel flow. To compare shapes fairly, keep their blockage ratio similar and small.

## 1.8 Simplifications

| Effect | Modeled | Consequence |
|---|:---:|---|
| Compressibility | no | valid for $\mathrm{Ma} < 0.3$ ([§1.2](#12-incompressibility)) |
| Viscosity | yes | negligible against the numerical viscosity of the grid. Kept so that the model stays complete if the scale or resolution changes |
| Boundary layers | no | thinner than a cell. Bodies with sharp edges (plates, boxes) separate at the edges, as in reality; on rounded bodies the separation point depends on the grid |
| Turbulence | no | only structures larger than a few cells are captured; there is no model of turbulent mixing below the grid scale |
| Third dimension | no | the section behaves like an infinitely long prism. In 2D, vortices cannot stretch and break up, so wakes stay more regular than in 3D |
| Heat, temperature | no | constant air properties at 20 °C |
| Gravity | no | it would only add hydrostatic pressure ([§1.1](#11-governing-equations)) |
