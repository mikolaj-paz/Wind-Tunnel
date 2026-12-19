# Benchmark `FluidSim2D`

Pomiary, z których wynikają stałe w `FluidSim2D` oraz marginesy i zakresy widoku w `SimulationController`.
Każdą wartość wybrano z wykresu, a nie na oko. Porównanie dotyczy wersji sprzed optymalizacji (commit `37a8bfa`) i obecnej.

## Przypadek testowy

- Tunel jak w scenie: wysokość 10 m, widoczna siatka $256 \times 144$ (komórka 6,9 cm), ściany u góry i u dołu.
- Walec o średnicy $D = 2{,}5\ \mathrm{m}$ (1/4 wysokości tunelu) na środku widocznego obszaru, $U = 5\ \mathrm{m/s}$, start z pustego tunelu.
- Czas bezwymiarowy $t^* = t\,U/D$. Ślad wirowy (ścieżka Kármána) rozwija się od $t^* \approx 20$. Średnie liczymy z $t^* = 40\ldots100$.
- $C_d$ i $C_l$ to siła ciśnienia na przeszkodę względem $\tfrac12 \rho U^2 D$. $St$ to częstotliwość zmian $C_l$ razy $D/U$.

> [!NOTE]
> **Próg widoczności:** zakres widoku ciśnienia to $C_p \in [-5, 1]$ (patrz [Zakresy widoku](#zakresy-widoku)), a mapa kolorów ma 256 kroków. Jeden krok to $6/256 = 0{,}0234\ C_p$.
> Różnica poniżej tej wartości jest na ekranie niewidoczna. Każdy wykres błędu ma tę linię.

## Wyniki

### Czas: $8{,}5\times$ szybciej na sekundę symulacji

![Rozkład czasu podkroku](charts/01_profile.png)

W starej wersji czas dzielił się mniej więcej po równo między adwekcję, dyfuzję i ciśnienie.

Liczby w ms na podkrok: stara wersja na $284 \times 146$, nowa na $332 \times 146$ (o 17% więcej komórek przez dłuższy wylot).

- **Dyfuzja** (38,7 → 0,4 ms): 30 iteracji Jacobiego zastąpiła jedna. Przy lepkości powietrza współczynnik
  $a = \nu\,\Delta t/\Delta x^2 \approx 4\cdot10^{-5}$, więc jedna iteracja różni się od rozwiązania dokładnego o rząd $a^2$.
- **Adwekcja** (28,4 → 9,0 ms): ten sam algorytm (śledzenie wstecz metodą midpoint, interpolacja dwuliniowa).
  Zmiany: bez wywołań `Mathf` w pętli, prędkość w punkcie startu brana wprost ze ścian zamiast interpolacji,
  maska przeszkody jako tablica 1D zamiast `bool[,]`, pominięte ściany wlotu i wylotu, które i tak nadpisują warunki brzegowe.
- **Ciśnienie** (42,3 → 6,6 ms): inny solver, opisany niżej. Jest jednocześnie szybszy i dokładny.

Mimo większej siatki podkrok jest $6{,}8\times$ szybszy (109,6 → 16,1 ms).
Robi też mniej podkroków (80 zamiast 100 na sekundę przy U = 5 m/s, patrz CFL).

![Skalowanie](charts/02_scaling.png)

Koszt nowej wersji rośnie liniowo z liczbą komórek (0,32–0,35 µs na komórkę, w starej 2,6 µs),
bo średnia liczba iteracji solvera rośnie z rozdzielczością tylko nieznacznie (2,15–2,75 od $128 \times 72$ do $512 \times 288$).
Przy siatce ze sceny jedna sekunda symulacji kosztuje 1,3 s obliczeń, czyli symulacja płynie w ~78% czasu rzeczywistego.
Siatka $192 \times 108$ mieści się w czasie rzeczywistym.

### Burst: $4{,}4\times$ szybciej, symulacja nadąża za czasem rzeczywistym

![Burst](charts/10_burst.png)

Pętle po komórkach kompiluje Burst: adwekcję, dyfuzję, wygładzanie, restrykcję i przedłużenie multigridu, operacje wektorowe PCG, dywergencję i korektę prędkości.
Wołane są wprost z wątku symulacji (direct call), nadal na jednym wątku. Sterowanie (V-cykl, pętla PCG, warunki brzegowe, eksport) zostaje w kodzie zarządzanym.
Algorytm i stałe bez zmian.

| ms na podkrok, siatka $332 \times 146$ | Mono | Burst | zysk |
|---|:---:|:---:|:---:|
| edytor, `Tools/FluidSim2D Benchmark` (`Step`, $t^* = 40\ldots100$) | 17,2 | 3,87 | $4{,}4\times$ |
| edytor, Play Mode na scenie | – | 4,2 | |
| build Windows, lokalny (Mono + Burst AOT) | – | 4,06 | |

| etap (profil z menu) | Mono | Burst | zysk |
|---|:---:|:---:|:---:|
| adwekcja | 10,32 | 1,61 | $6{,}4\times$ |
| solver ciśnienia | 6,02 | 2,02 | $3{,}0\times$ |
| dyfuzja | 0,55 | 0,11 | $5{,}2\times$ |
| dywergencja i korekta prędkości | 0,27 | 0,05 | $5{,}2\times$ |
| warunki brzegowe i eksport (bez Burst) | 0,07 | 0,06 | |

Jedna sekunda symulacji (80 podkroków przy $U = 5\ \mathrm{m/s}$) kosztuje 0,31 s obliczeń zamiast 1,4 s.
Solver zyskuje najmniej. Dalsze przyspieszenia (osobne tablice kolorów w wygładzaniu, wektoryzacja adwekcji, wątki) są poza zakresem tego etapu.

Poprawność:
- Na Mono kod po przeniesieniu daje wyniki identyczne bit w bit z wersją sprzed zmiany (pola, siły i zbieżność solvera z benchmarku).
  To sprawdza indeksy i zakresy pętli, bo kod ze wskaźnikami nie ma kontroli zakresów.
- Burst zaokrągla po każdym działaniu `float`, a Mono liczy wyrażenia `float` w `double` i zaokrągla przy zapisie. Dlatego wyniki różnią się na poziomie zaokrągleń.
  W $t^* = 8$ RMS różnicy $C_p$ wynosi $3{,}0\cdot10^{-4}$, max $1{,}2\cdot10^{-3}$ (krok mapy kolorów: 0,0234).
  $C_d$ (1,984) i RMS $C_l$ (1,163) są identyczne do czterech cyfr, $St$ różni się o 0,2% (0,2412 i 0,2416).
- Mono w edytorze też różni się od `mono.exe` poza Unity od pierwszego kroku, na tym samym poziomie (RMS $1{,}1\cdot10^{-4}$, $St$ 0,2416). Przyczyny nie badaliśmy.

> [!NOTE]
> Pomiar w edytorze: menu `Tools/FluidSim2D Benchmark` z kodem w trybie Release, *Jobs > Burst > Enable Compilation* włączonym (albo wyłączonym dla Mono) i *Safety Checks* wyłączonymi.
> Menu zapisuje przebieg `results/runs/unity_burst.*` albo `unity_mono.*` w formacie benchmarku oraz wiersze `burst` / `mono-edytor` w `results/profile.csv`.
> `run.sh` czyści `results/`, więc po nim menu trzeba uruchomić ponownie.
> Profil z menu i profil benchmarku używają tej samej tolerancji ciśnienia co `FluidSim2D.Project` (średnio 2,46 i 2,43 iteracji na podkrok).

### Ciśnienie: stary solver nie zbiegał

![Zbieżność solverów](charts/03_solver.png)

Wykres pokazuje błąd $C_p$ jednego podkroku względem rozwiązania dokładnego tego samego układu, na rozwiniętym śladzie.

- **SOR, 30 iteracji od zera (stara wersja):** błąd max $1{,}9\ C_p$ (RMS 0,69). Nawet 800 iteracji zostawia 0,63.
  Najwolniej zbiegają gładkie składowe w skali całego tunelu (od wlotu do wylotu ~300 komórek).
  W starym widoku ciśnienia lokalne szczegóły przy przeszkodzie były rozpoznawalne, ale poziom ciśnienia w dużej skali już nie.
- **MIC(0)-PCG** (pierwsza próba): zbiega dopiero po ~100 iteracjach (150 ms).
  Gorzej, że z kryterium stopu na dywergencji (resztę) i startem od poprzedniego ciśnienia kończy po 2 iteracjach
  z dywergencją $10^{-3}$, a błąd $C_p$ zostaje na poziomie 0,11 RMS (0,29 max). Gładki błąd ciśnienia prawie nie zmienia dywergencji,
  więc kryterium go nie widzi i błąd przenosi się z kroku na krok. To przy okazji tłumaczy obserwację z komentarza starej wersji,
  że start od poprzedniego phi „rozbiega się”.
- **MGPCG** (wybrany): PCG z V-cyklem multigridu jako preconditionerem (McAdams, Sifakis, Teran 2010).
  Multigrid usuwa gładkie składowe na rzadszych siatkach. Od zera w 6 iteracjach (13 ms) osiąga błąd max 0,0015,
  a od poprzedniego ciśnienia jedna iteracja (3,6 ms) daje 0,0099.
  Wynik preconditionera $z = M^{-1} r$ przybliża sam błąd ciśnienia, więc kryterium stopu jest wyrażone w jednostkach $C_p$,
  a nie dywergencji. Wszystkie poziomy multigridu przebudowuje `SetObstacle`.

### Tolerancja ciśnienia: $0{,}01\ C_p$

![Tolerancja](charts/04_tolerance.png)

Podczas przebiegu co 5 kroków ten sam układ jest rozwiązywany do końca, a prawdziwy błąd porównywany z wynikiem symulacji.
Przebieg nie jest przy tym zaburzany. 0,01 to najluźniejsza zmierzona tolerancja, przy której błąd ani razu nie przekroczył kroku mapy kolorów
(max 0,0095, czyli 0,4 kroku; 95% kroków poniżej 0,0084). Dywergencja po projekcji wynosi wtedy max $1{,}2\cdot10^{-3}\ U/\Delta x$. Średnio ~2,5 iteracji na podkrok.
Przy 0,03 najgorszy krok ma błąd 0,025, czyli ponad krok, więc zmiana bywa widoczna, a oszczędność to tylko ~1,1 ms (7%). Przy 0,001 koszt rośnie o ~18%.
> [!TIP]
> Tolerancja jest dobrana do szerokości zakresu $C_p$, dlatego zakres jest stałą, a nie polem w inspektorze.
> Węższy zakres wymagałby proporcjonalnie mniejszej tolerancji.

Pozostałe stałe solvera również wynikają z pomiaru:

| Stała | Wartość | Pomiar |
|---|:---:|---|
| przejścia wygładzania w V-cyklu | 2 | czas solvera na podkrok (średnia z dwóch pomiarów) 1: 5,95 ms, 2: 6,45 ms, 3: 6,81 ms. 1 jest o ~0,5 ms (3% podkroku) szybsze, ale tolerancja była weryfikowana tylko dla 2 |
| limit iteracji | 50 | najwięcej zmierzone 9 (start od zera); limit chroni tylko przed zawieszeniem przy awarii |

### Powietrze: stałe zamiast suwaków, bez temperatury

![Lepkość](charts/05_viscosity.png)

- **Gęstość** skraca się w obu widokach: $C_p = \dfrac{p}{\tfrac12 \rho U^2}$ i $|\mathbf{v}|/U$. Wpływa tylko na ciśnienie w Pa.
  Stała to $1{,}204\ \mathrm{kg/m^3}$ (20 °C, 101 325 Pa, $\rho = p/(RT)$).
- **Lepkość** powietrza ($\nu = 1{,}506\cdot10^{-5}\ \mathrm{m^2/s}$, wzór Sutherlanda) zmienia pole $C_p$ o $1{,}7\cdot10^{-4}$ RMS (max $5{,}8\cdot10^{-4}$).
  To $140\times$ mniej niż krok mapy kolorów i $10\times$ mniej niż błąd samego solvera przy domyślnej tolerancji. $C_d$, RMS $C_l$ i $St$ są identyczne jak przy $\nu = 0$.
  Widoczny wpływ pojawia się dopiero od $\nu \approx 10^{-3}\ \mathrm{m^2/s}$, czyli tam, gdzie zaczyna dominować lepkość numeryczna adwekcji.
  Przy tej siatce lepkość powietrza jest od niej mniejsza o dwa rzędy wielkości.
- **Temperatura** zmienia ν o ±20% w zakresie 0…50 °C, a gęstość i tak się skraca. Suwak temperatury nie zmieniłby więc niczego na ekranie.
  Dawna domyślna lepkość $5\cdot10^{-4}$ dawała już mierzalną różnicę (0,006 RMS, 0,019 max).

Lepkość powietrza zostaje w modelu: kosztuje 0,4 ms na podkrok (2,5%), a model pozostaje fizycznie kompletny,
gdyby kiedyś zmieniła się skala tunelu albo rozdzielczość.

### Krok czasowy: $\mathrm{CFL} = 1$ względem prędkości napływu

![CFL](charts/06_cfl.png)

Stara wersja miała stały podkrok 0,01 s, czyli przy $U = 5\ \mathrm{m/s}$ CFL wynosił 0,72, a przy $U = 1\ \mathrm{m/s}$ tylko 0,14.
Nowa wersja dzieli krok tak, żeby powietrze z prędkością napływu przechodziło najwyżej 1 komórkę na podkrok.

- Mniejszy CFL to więcej interpolacji na sekundę, a więc więcej dyfuzji numerycznej. Wiry w śladzie słabną
  (RMS $C_l$ 1,10 przy 0,25, 1,16 przy 1), a koszt rośnie odwrotnie do CFL.
- Między CFL 1 a 1,5 wyniki są na plateau. Przy 2 wiry znów słabną (RMS $C_l$ 1,11), a za płytką grubości 2 komórek pojawia się
  ~$2{,}5\times$ większa prędkość „przeciekająca” przez przeszkodę.
- CFL 1 to największa wartość, przy której ślad w przepływie swobodnym nie przeskakuje komórki.
  1,5 daje te same liczby dla walca przy koszcie −25%, ale nie sprawdzaliśmy go na przeszkodach grubości 1 komórki (np. krawędź spływu profilu).

![Prędkość napływu](charts/08_speed.png)

Bez fizycznej lepkości (patrz wyżej) przepływ przy innym U to ten sam przepływ w innym tempie,
więc pole w $t^* = 8$ powinno być identyczne. Stara wersja przez stały podkrok 0,01 s różniła się o 0,63 RMS przy $U = 1\ \mathrm{m/s}$
(CFL 0,14) i o 0,15 przy $U = 20\ \mathrm{m/s}$. Nowa różni się o 0,012 przy 20 m/s i o 0,040 przy 1 m/s.
Reszta różnicy przy 1 m/s wynika z limitu 0,05 s symulacji na jedno wywołanie `Step` (`MaxFrameTime`):
jeden podkrok 0,05 s przy $U = 1\ \mathrm{m/s}$ to CFL 0,72, a nie ~1. Usunięcie tego wymaga kroku o stałej długości z akumulacją czasu
między klatkami. Przy małych prędkościach obraz odświeżałby się wtedy rzadziej niż klatki (przy 1 m/s co ~70 ms).

### Marginesy poza ekranem

![Marginesy](charts/07_margins.png)

- **Wylot:** błąd średniego Cp w widocznym obszarze zależy od długości marginesu w metrach, a nie od liczby komórek.
  Krzywe dla $256 \times 144$ i $128 \times 72$ pokrywają się w jednostkach wysokości tunelu. Stare 24 komórki (0,17 wysokości przy $256 \times 144$)
  dawały 0,041 RMS, czyli 1,8 kroku mapy kolorów. Nowa wartość to **0,5 wysokości tunelu** (72 komórki przy $256 \times 144$):
  0,005 RMS przy $256 \times 144$ i 0,004 przy $128 \times 72$. Kosztuje +17% komórek.
- **Wlot:** 0, 4 i 16 komórek różnią się od 64 o najwyżej 0,001 RMS. Zostaje 4.
- **Ściany:** 1 rząd. Rząd 0 i ostatni to ściana tunelu, więc ten margines tylko chowa ją za krawędzią ekranu. To kwestia definicji tunelu, nie dokładności.

### Zakresy widoku

Zakres ma objąć wszystkie wartości, które realnie występują, i nie marnować kolorów na te, które nie występują.
Pomiar: pola w widocznym obszarze (komórki płynu) w $t^* = 8$, $t^* = 100$ i średnie $t^* = 40\ldots100$, dla walca
przy $U = 1, 5, 20\ \mathrm{m/s}$ i dla płytki (pionowa, wysokość $D$, grubość 2 komórek).

| | walec | płytka |
|---|:---:|:---:|
| max $C_p$ | 0,96–0,97 | 0,98 |
| min $C_p$ | −2,80 … −3,14 | −4,66 … −4,80 |
| max $\lvert\mathbf{v}\rvert/U$ | 1,60–1,93 | 2,16–2,44 |
| komórki z $C_p < -2$ (stary zakres) | 2–34% | 34–46% |
| komórki z $C_p < -3$ | 0–1,6% | 19–39% |

- **Ciśnienie $[-5, 1]$.** $C_p$ nie przekracza 1 (punkt spiętrzenia, ciśnienie odniesienia na wlocie) w żadnym przebiegu,
  więc stary zakres $[-2, 2]$ marnował prawie połowę kolorów. Ssanie sięga −4,8 za płytką, a za nią na ekranie jest cały ślad:
  przy $[-2, 2]$ 46% pola płytki miało jeden, nasycony kolor, a przy $[-3, 1]$ nadal 39%. Przecięcia modeli 3D to częściej
  ciała tępe jak płytka niż opływowe jak walec. $[-5, 1]$ nie obcina niczego w żadnym przebiegu.
  Szerokość 6 zamiast 4 powiększa krok mapy kolorów z 0,0156 do 0,0234, a tolerancja 0,01 nadal mieści się w nim z zapasem.
- **Prędkość $[0, 2{,}5]$.** Max $2{,}44\,U$ (płytka). Ten sam zakres co ciśnienie, przeliczony z równania Bernoulliego:
  $C_p = 1 - (\lvert\mathbf{v}\rvert/U)^2$ daje dla $2{,}5\,U$ wartość $-5{,}25$. Środek mapy (biały) to prędkość napływu.

### Pola i siły: stara i nowa wersja

![Pola](charts/09_fields.png)

| $t^* = 40\ldots100$ | $C_d$ | RMS $C_l$ | $St$ |
|---|:---:|:---:|:---:|
| stara wersja | 0,86 | 0,29 | 0,15 |
| nowa wersja | 1,98 | 1,16 | 0,24 |

Dla walca w nieograniczonym przepływie $St \approx 0{,}2$, a $C_d \approx 1{,}2$. Blokada 25% przekroju tunelu podnosi obie wartości.
Stara wersja leży poniżej wartości bez ścian, czyli niefizycznie. Różni się też częstotliwość odrywania wirów,
więc niezbieżna projekcja psuła nie tylko wyświetlane ciśnienie, ale i sam przepływ.
Widać to po masie. Średnie $u/U$ na lewej krawędzi ekranu wynosi w obu wersjach ~1, a na prawej w starej 0,84 ($t^* = 8$),
0,92 ($t^* = 100$) i 0,68 średnio w $t^* = 40\ldots100$. W nowej wersji na obu krawędziach jest 1,000.
Pasy wirowości przy górnej i dolnej ścianie w starej wersji to warstwa przyścienna z lepkości $5\cdot10^{-4}$.

## Ograniczenia pomiaru

> [!WARNING]
> Wyniki dotyczą jednej geometrii i jednej platformy. Poniższe punkty określają zakres, w którym są ważne.

- Czas wersji bez Burst mierzony w `mono.exe` z Unity poza edytorem. W edytorze (kod Release) jest zbliżony: 17,2 ms na podkrok.
- Burst zmierzony w edytorze i w buildzie Windows zbudowanym lokalnie na Windows. Build Windows z CI (kompilacja krzyżowa na Linuksie) i build Linux (IL2CPP) nie były sprawdzane.
  Build bez kodu Burst (brak `lib_burst_generated.*` w `*_Data/Plugins/x86_64/`) działa na wersji zarządzanej, z czasem jak w kolumnie Mono.
- Jedna geometria (walec, 25% wysokości tunelu) i płytka. Większy obiekt ma dłuższy ślad i może potrzebować dłuższego wylotu.
- Zakresy widoku zmierzone dla walca i płytki o blokadzie 25%. Obiekt zajmujący większą część tunelu może przekroczyć $C_p = -5$; poniżej kolor jest nasycony.
- Ciśnienie w multigridzie ma sprawdzoną zbieżność dla tej geometrii i siatek $128 \times 72 \ldots 512 \times 288$. Obiekty z zamkniętymi pustymi wnętrzami (płyn otoczony ciałem stałym) nie były testowane.
