# 2. Domain and grid

[← Physical model](1-physical-model.md) · [Overview](README.md) · [Next: Time integration →](3-time-integration.md)

This part describes the space the equations are solved in: the size of the tunnel, the grid, how the body is put onto the grid, and how the boundary conditions look in discrete form.

## 2.1 Tunnel and margins

The visible test section is $H = 10$ m tall and keeps a 16:9 aspect ratio, so it is 17.8 m long. It is divided into $n_x \times n_y$ square cells: 256 × 144 in the scene (changing one dimension in the inspector updates the other). The cell size is

```math
\Delta x = \frac{H}{n_y} = \frac{10\ \mathrm{m}}{144} \approx 6.94\ \mathrm{cm}
```

The simulated grid is larger than the visible one. Margins hidden behind the screen edges move the artificial boundaries away from the area on screen:

```
         i = 0   4                                 4 + nx            Nx
             ┌───┬───────────────────────────────────┬────────────────┐
  j = Ny−1   │▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒ wall row ▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒│
             ├───┼───────────────────────────────────┼────────────────┤
             │   │                                   │                │
   U ───►    │   │       visible area  nx × ny       │ outlet margin  │  ───►
             │   │                                   │     0.5 H      │
             ├───┼───────────────────────────────────┼────────────────┤
  j = 0      │▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒ wall row ▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒▒│
             └───┴───────────────────────────────────┴────────────────┘
```

| Margin | Size | Why |
|---|---|---|
| Inlet | 4 cells | puts the inflow condition a few cells upstream of the screen edge. The inflow is uniform, so a short margin is enough |
| Outlet | $\lceil 0.5\,n_y\rceil$ cells $= 0.5\,H$ (72 in the scene) | the outlet imposes one pressure across the whole exit, which a real wake does not have. The error this causes fades with *physical* distance from the outlet, so the margin is set in tunnel heights, not in cells |
| Walls | 1 row at the top and bottom | rows $0$ and $N_y - 1$ are the solid tunnel walls. The margin places them just behind the screen edges |

The simulated grid is therefore

```math
N_x = 4 + n_x + \lceil 0.5\,n_y \rceil,
\qquad
N_y = n_y + 2
```

In the scene this is 332 × 146 = 48 472 cells, of which 76 % are visible.

## 2.2 Staggered grid

The grid is a staggered *marker-and-cell* (MAC) grid [[2]](README.md#references): pressure lives at cell centers, and each velocity component lives on the cell faces it crosses.

```
                 v[i, j+1]
            ┌────────▲────────┐
            │                 │
 u[i, j] ──►│     φ[i, j]     │──► u[i+1, j]
            │                 │
            └────────▲────────┘
                  v[i, j]
```

With cell $(i, j)$ covering $[i, i+1] \times [j, j+1]$ in cell units:

| Quantity | Position | Count | Array index |
|---|---|---|---|
| $\varphi_{i,j}$ | $(i + \tfrac12,\ j + \tfrac12)$, cell center | $N_x \times N_y$ | $i + jN_x$ |
| $u_{i,j}$ | $(i,\ j + \tfrac12)$, left face | $(N_x + 1) \times N_y$ | $i + j(N_x + 1)$ |
| $v_{i,j}$ | $(i + \tfrac12,\ j)$, bottom face | $N_x \times (N_y + 1)$ | $i + jN_x$ |

The staggering puts each quantity exactly where the projection needs it ([part 4](4-pressure-projection.md)). The divergence of a cell is the net flow through its four faces, and the pressure difference between two cells acts on the face between them:

```math
(\nabla\cdot\mathbf u)_{i,j} \approx \frac{u_{i+1,j} - u_{i,j} + v_{i,j+1} - v_{i,j}}{\Delta x},
\qquad
\left.\frac{\partial\varphi}{\partial x}\right|_{u_{i,j}} \approx \frac{\varphi_{i,j} - \varphi_{i-1,j}}{\Delta x}
```

Both are second-order central differences over a single cell. Unlike a grid with all quantities at the centers, the MAC grid cannot produce a "checkerboard" pressure that oscillates from cell to cell while staying invisible to the velocity. A wall is simply a face whose velocity is zero, so walls are exactly impermeable.

The price is that a velocity component is sometimes needed where it is not stored. For example, $v$ at a $u$ face is the average of the four nearest $v$ faces ([§3.3](3-time-integration.md#33-advection)).

## 2.3 Obstacle rasterization

The cross-section arrives as a set of closed polygons in the plane of the tunnel. It is turned into a solid mask with one value per cell:

> A cell is solid if and only if its **center** lies inside the section.

The inside test uses the even–odd rule, evaluated row by row as a scanline. The horizontal line through the cell centers of row $j$ is intersected with every polygon edge, and the crossing points are sorted. The cells between the 1st and 2nd crossing, the 3rd and 4th, and so on, are then filled. This handles several separate parts and holes in the section without extra logic.

Sampling at cell centers has consequences:

- curved surfaces become staircases with a step of $\Delta x$,
- a part thinner than a cell appears only where it covers cell centers. It may become a line one cell thick, get gaps, or vanish,
- a small movement of the model changes the mask only when an edge crosses a cell center.

The mask is rebuilt whenever the section changes (cutting plane, model, scale, or vertical position, e.g. after the model is placed on the floor). The new mask reaches the simulation between two steps. The velocity field is kept, so the flow adapts to the new shape instead of starting over.

## 2.4 Masks

From the solid mask, the simulation derives a fluid mask once per obstacle change:

```math
\text{fluid}_{i,j} = \lnot\,\text{solid}_{i,j} \;\land\; 0 < j < N_y - 1
```

Rows $0$ and $N_y - 1$ are the tunnel walls. Two face masks follow from it:

- a $u$ face is **blocked** if either of the two cells it separates is not fluid. The inlet face ($i = 0$) and the outlet face ($i = N_x$) border only one cell, so they depend on that cell alone,
- a $v$ face is blocked by the same rule. All $v$ faces touching a wall row are blocked.

The simulation keeps one **invariant**: the velocity on a blocked face is always zero. Every stage skips blocked faces, so the invariant holds by construction. When the obstacle changes, the faces that became blocked are zeroed once. No flow can cross a blocked face, which makes the walls and the body exactly impermeable.

The masks also define the pressure matrix ([§4.2](4-pressure-projection.md#42-discrete-poisson-equation)) and all multigrid levels ([§4.4](4-pressure-projection.md#44-multigrid-preconditioner)), which are rebuilt together with them.

## 2.5 Boundary conditions on the grid

| Boundary | Velocity | Pressure $\varphi$ |
|---|---|---|
| Inlet faces $u_{0,j}$ | set to $U$ | Neumann: the projection never changes inlet faces |
| Outlet faces $u_{N_x,j}$ | copied from $u_{N_x-1,j}$ (zero gradient), then corrected by the projection | Dirichlet: $\varphi = 0$ in a ghost cell beyond the last column |
| Walls and body | 0 on every blocked face (the invariant) | Neumann: no coupling across a blocked face |
| Floor and ceiling, tangential | free-slip: advection samples $u$ only from fluid rows | – |
| Body, tangential | not prescribed (see below) | – |

The velocity conditions are applied before advection, after advection, and after diffusion. They are not applied after the projection. Copying $u_{N_x-1,j}$ to the outlet face again would overwrite the corrected outlet velocity and leave the last column with nonzero divergence.

**Tangential velocity at the body.** Neither a slip nor a no-slip condition is enforced. Faces inside the body hold zero, and both transport stages see them: bilinear interpolation near the surface mixes them in, and diffusion counts them as neighbors. A backtrace that ends inside the body keeps the face's previous value ([§3.3](3-time-integration.md#33-advection)). The net effect is a weak friction at the surface that depends on the grid, not on the viscosity of air.
