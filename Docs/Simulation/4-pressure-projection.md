# 4. Pressure projection

[← Time integration](3-time-integration.md) · [Overview](README.md) · [Next: Output and visualization →](5-output-and-visualization.md)

This part describes the stage that makes the flow incompressible and produces the pressure field. It takes most of the computation time in a substep.

## 4.1 Projection

After advection and diffusion, the velocity $\mathbf u^{\ast\ast}$ is no longer divergence-free: it would compress the air in some places and thin it out in others. The projection removes that part. By the Helmholtz–Hodge decomposition, every vector field is the sum of a divergence-free field and a gradient. The projection looks for the kinematic pressure $\varphi$ whose gradient, applied over one substep, cancels the divergence:

```math
\mathbf u^{n+1} = \mathbf u^{\ast\ast} - \Delta t\,\nabla\varphi,
\qquad
\nabla\cdot\mathbf u^{n+1} = 0
\quad\Longrightarrow\quad
\nabla^2\varphi = \frac{\nabla\cdot\mathbf u^{\ast\ast}}{\Delta t}
```

This is the pressure term of the Navier–Stokes equations, applied as a separate stage (Chorin's projection method [[5]](README.md#references)). The displayed pressure is this $\varphi$ multiplied by $\rho$. In an incompressible flow, pressure is not an independent quantity: it is exactly what keeps the flow incompressible.

The boundary conditions for $\varphi$ follow from those for the velocity:

- where the normal velocity is prescribed (walls, body, inlet), the projection must not change it: $\partial\varphi/\partial n = 0$ (Neumann),
- at the open outlet, $\varphi = 0$ (Dirichlet). This also fixes the constant that $\varphi$ would otherwise be free to shift by.

## 4.2 Discrete Poisson equation

On the MAC grid ([§2.2](2-domain-and-grid.md#22-staggered-grid)), the Poisson equation gives one equation per fluid cell $c = (i, j)$. With $F(c)$ the set of its fluid neighbors, and after multiplying by $-\Delta x^2$:

```math
\sum_{k \in F(c)} \left(\varphi_c - \varphi_k\right) \;+\; [\,i = N_x - 1\,]\;\varphi_c
\;=\; -\frac{\Delta x}{\Delta t}\left(u_{i+1,j} - u_{i,j} + v_{i,j+1} - v_{i,j}\right)
```

- A non-fluid neighbor does not appear in the sum. This is the Neumann condition: no pressure difference acts across a closed face.
- The bracket is 1 in the last column and 0 elsewhere. It stands for a ghost cell beyond the outlet with $\varphi = 0$: the Dirichlet condition.

In matrix form this is $A\boldsymbol\varphi = \mathbf b$, where $A$ is the discrete $-\Delta x^2\nabla^2$:

| Entry | Value |
|---|---|
| diagonal $A_{cc}$ | number of fluid neighbors, plus 1 in the outlet column |
| off-diagonal $A_{ck}$ | $-1$ if $c$ and $k$ are adjacent fluid cells, otherwise 0 |
| row of a non-fluid cell | all zeros |

$A$ is symmetric and, thanks to the Dirichlet outlet, positive definite. It is stored as three arrays: the diagonal, and the couplings to the right and upper neighbors. The couplings to the left and lower neighbors follow from symmetry. Rows of non-fluid cells are all zero, so the solver loops over whole rows without branching.

Once $\varphi$ is known, the velocity is corrected on every open face:

```math
u_{i,j} \leftarrow u_{i,j} - \frac{\Delta t}{\Delta x}\left(\varphi_{i,j} - \varphi_{i-1,j}\right),
\qquad
v_{i,j} \leftarrow v_{i,j} - \frac{\Delta t}{\Delta x}\left(\varphi_{i,j} - \varphi_{i,j-1}\right)
```

On the outlet faces the ghost value is zero, so $u_{N_x,j} \leftarrow u_{N_x,j} + \frac{\Delta t}{\Delta x}\,\varphi_{N_x-1,j}$. Inlet faces and blocked faces stay unchanged.

Substituting the correction into the divergence of a cell shows how closely the two are linked. The divergence left after the correction is

```math
\left(\nabla\cdot\mathbf u^{n+1}\right)_c = -\frac{\Delta t}{\Delta x^2}\,r_c,
\qquad
\mathbf r = \mathbf b - A\boldsymbol\varphi
```

so the residual of the linear system is exactly the remaining divergence.

> [!CAUTION]
> A pocket of fluid completely enclosed by the body (a closed cavity in the section) is not connected to the outlet. Its block of $A$ is a pure Neumann Laplacian: singular, with a pressure defined only up to a constant. The solver is not designed for this case.

## 4.3 Preconditioned conjugate gradient

$A$ is large (one row per cell, about 48 000 in the scene) and sparse, so the system is solved iteratively, with the preconditioned conjugate gradient method (PCG). The preconditioner $M \approx A$ is one multigrid V-cycle ([§4.4](#44-multigrid-preconditioner)). It turns a residual into an approximate correction $\mathbf z = M^{-1}\mathbf r$.

```math
\begin{aligned}
&\mathbf r_0 = \mathbf b - A\boldsymbol\varphi_0, \quad \mathbf z_0 = M^{-1}\mathbf r_0, \quad \mathbf s_0 = \mathbf z_0, \quad \sigma_0 = \mathbf z_0^\top\mathbf r_0 \\
&\text{for } k = 0, 1, 2, \ldots \\
&\qquad \alpha_k = \sigma_k \,/\, \mathbf s_k^\top A\,\mathbf s_k \\
&\qquad \boldsymbol\varphi_{k+1} = \boldsymbol\varphi_k + \alpha_k\,\mathbf s_k, \quad \mathbf r_{k+1} = \mathbf r_k - \alpha_k\,A\,\mathbf s_k \\
&\qquad \mathbf z_{k+1} = M^{-1}\mathbf r_{k+1} \\
&\qquad \sigma_{k+1} = \mathbf z_{k+1}^\top\mathbf r_{k+1}, \quad \mathbf s_{k+1} = \mathbf z_{k+1} + \frac{\sigma_{k+1}}{\sigma_k}\,\mathbf s_k
\end{aligned}
```

The loop ends as soon as $\mathbf z$ is small enough ([§4.5](#45-stopping-criterion)). This is checked after every application of $M^{-1}$, including $\mathbf z_0$, so a substep that needs no correction costs no iterations.

- **Warm start.** $\boldsymbol\varphi_0$ is the pressure from the previous substep. Pressure changes little over one substep, so usually 1–3 iterations suffice. After a reset or an obstacle change, it takes more.
- **Precision.** Vectors are stored as `float`, while dot products are accumulated in `double`, so that sums over tens of thousands of cells keep their precision.
- **Breakdown guard.** If $\mathbf s^\top A\,\mathbf s \le 0$, the residual is already zero to `float` precision and the loop stops.
- **Iteration limit.** 50, only to protect against a hang if something goes wrong. Normal substeps stay far below it.

## 4.4 Multigrid preconditioner

Simple relaxation methods such as Jacobi or Gauss–Seidel remove local, high-frequency errors in a few sweeps. An error that is smooth across the whole tunnel spreads only about one cell per sweep, though, and the tunnel is hundreds of cells long. Plain CG, or CG with an incomplete-Cholesky preconditioner, does better, but its iteration count still grows with the grid size. Multigrid moves the error to coarser grids, where a smooth error looks oscillatory and is quick to remove again. With one multigrid V-cycle as the PCG preconditioner (MGPCG [[4]](README.md#references)), the iteration count is practically independent of the grid size.

**Hierarchy.** Level 0 is the pressure grid. Each coarser level halves both dimensions, rounding up, and keeps one wall row at the top and bottom. Coarsening stops at the first level where the width or the number of interior rows drops below 4. In the scene (width × interior rows):

```
332×144 → 166×72 → 83×36 → 42×18 → 21×9 → 11×5 → 6×3        7 levels
```

A coarse cell is fluid if any of its 2 × 2 children is fluid, so narrow channels of fluid survive on the coarser levels. Each level gets its own operator, discretized anew with the rules of level 0: 5-point stencil, Neumann next to non-fluid cells, $\varphi = 0$ beyond the right edge. The hierarchy is rebuilt only when the obstacle changes.

**Transfer between levels.**

- *Restriction* (fine → coarse): the coarse right-hand side is the **sum** of the residuals of the four children, $b^{l+1}_C = \sum_{c \in C} r^l_c$. It is a sum rather than an average because the coarse operator has the same unit coefficients over twice the spacing: it represents $-(2\Delta x)^2\nabla^2$, four times the fine one.
- *Prolongation* (coarse → fine): each fluid child adds its parent's correction, so the correction is constant over each 2 × 2 block. Restriction is the transpose of prolongation.

**Smoother.** Red–black Gauss–Seidel. Because the off-diagonal entries are $-1$, one update of cell $c$ is

```math
\varphi_c \leftarrow \frac{1}{A_{cc}}\Big(b_c + \sum_{k \in F(c)} \varphi_k\Big)
```

Cells are colored like a chessboard. All red cells ($i + j$ even) are updated first, then all black ones. Each color reads only the other, so the order within a color does not matter.

**V-cycle** on level $l$ with right-hand side $\mathbf b$, starting from $\mathbf x = 0$:

1. On the coarsest level: 50 sweeps red → black, then 50 sweeps black → red. Done.
2. 2 sweeps red → black (pre-smoothing).
3. Restrict the residual $\mathbf b - A\mathbf x$ to level $l + 1$ and run the V-cycle there.
4. Prolongate the coarse correction and add it to $\mathbf x$.
5. 2 sweeps black → red (post-smoothing).

PCG needs a symmetric preconditioner, and this cycle is symmetric by construction. Post-smoothing mirrors pre-smoothing in reverse color order, restriction is the transpose of prolongation, and the coarsest solve is mirrored in the same way.

## 4.5 Stopping criterion

A pressure solver usually stops when the residual, i.e. the remaining divergence ([§4.2](#42-discrete-poisson-equation)), is small. Here that test is not good enough, because the solution is displayed. A pressure error that is smooth on the scale of the tunnel barely changes the divergence: $A$ scales an error mode with a wavelength of $\lambda$ cells by about $(2\pi/\lambda)^2$, which for $\lambda = 300$ is $4\cdot10^{-4}$. The velocity is then almost divergence-free, but the colors of the whole pressure map are off.

The preconditioner offers a better measure. Since $M \approx A$, the vector $\mathbf z = M^{-1}\mathbf r \approx A^{-1}\mathbf r = \boldsymbol\varphi_\text{exact} - \boldsymbol\varphi$ estimates the remaining error of the pressure itself. The solver stops when

```math
\lVert\mathbf z\rVert_\infty \;\le\; \tau_\varphi = \tau_{C_p}\cdot\tfrac12 U^2,
\qquad
\tau_{C_p} = 0.01
```

For the kinematic pressure $C_p = \varphi/(\tfrac12 U^2)$, so $\tau_{C_p}$ is the tolerated error in every cell, in units of $C_p$. It is chosen against what the eye can see. The pressure color map spans $C_p \in [-5, 1]$ with 256 colors, so one color step is $6/256 \approx 0.023$, more than twice the tolerance. The remaining error is practically invisible.

> [!IMPORTANT]
> The tolerance is tied to the width of the $C_p$ range. That is why the view ranges are constants and not inspector settings: a narrower range would need a proportionally smaller tolerance.
