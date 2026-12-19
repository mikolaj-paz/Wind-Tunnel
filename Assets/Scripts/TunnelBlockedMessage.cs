using ImGuiNET;
using UnityEngine;
using Num = System.Numerics;

// Komunikat ImGui na środku ekranu, gdy model zatyka tunel i symulacja stoi.
public class TunnelBlockedMessage : MonoBehaviour
{
    [SerializeField] private SimulationController simulationController;
    [SerializeField, Range(1f, 4f)] private float fontScale = 2f; // względem czcionki bazowej; skalę ekranu dokłada ImGuiStyleSettings

    private void OnEnable() => UImGui.UImGuiUtility.Layout += OnLayout;
    private void OnDisable() => UImGui.UImGuiUtility.Layout -= OnLayout;

    // NoFocusOnAppearing: pojawienie się w trakcie przeciągania suwaka skali nie przerywa przeciągania.
    private void OnLayout(UImGui.UImGui ui)
    {
        if (!simulationController.Blocked) return;
        ImGui.SetNextWindowPos(ImGui.GetIO().DisplaySize * 0.5f, ImGuiCond.Always, new Num.Vector2(0.5f, 0.5f));
        ImGui.Begin("##TunnelBlocked", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs |
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing);
        // Rozmiar bez skali ekranu: ImGui mnoży go przez FontScaleMain i rasteryzuje glify w docelowym rozmiarze (atlas dynamiczny), więc tekst jest ostry.
        ImGui.PushFont(ImGui.GetFont(), ImGui.GetStyle().FontSizeBase * fontScale);
        ImGui.Text("Model blokuje przepływ, symulacja wstrzymana");
        ImGui.TextDisabled("Zmniejsz skalę albo przesuń model");
        ImGui.PopFont();
        ImGui.End();
    }
}
