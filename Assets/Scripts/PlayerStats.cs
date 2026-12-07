
using System;
using UnityEngine;

public class PlayerStats : MonoBehaviour
{
    private const int PreyHealthCap = 30;
    public int CurrentHunger = 100;
    public int MaxHunger = 100;
    [Min(1)] public int HungerTickTimeGate = 5;
    [SerializeField] float HungerTickTime;
    public float HungerSaturationSeconds { get; private set; }
    public float HungerDrainSeconds { get; private set; }
    public float HungerDrainMultiplier { get; private set; } = 1f;

    public int MaxHealth = 100;
    public int CurrentHealth = 100;

    public float invincibilityTime = 0.5f;
    private float _invincibilityTime;

    public bool dead;
    public bool targetable;
    private bool simpleHunger;

    public static event Action OnPlayerDamaged;

    private void Awake()
    {
        _invincibilityTime = invincibilityTime;
        CurrentHealth = MaxHealth;
        CurrentHunger = MaxHunger;
    }

    public void Update()
    {
        if (GameModeController.IsWorldPauseOpen || SimulationClock.Instance == null) return;
        TickVitals(SimulationClock.Instance.SimulationDeltaTime);
    }

    internal void UseSimpleHunger()
    {
        simpleHunger = true;
        enabled = false; // The prey pawn ticks these stats only while its terrain is loaded.
        MaxHealth = Mathf.Min(MaxHealth, PreyHealthCap);
        CurrentHealth = Mathf.Min(CurrentHealth, MaxHealth);
        HungerSaturationSeconds = HungerDrainSeconds = 0f;
        HungerDrainMultiplier = 1f;
    }

    internal void TickVitals(float seconds)
    {
        if (seconds <= 0f || dead) return;

        _invincibilityTime = Mathf.Max(0f, _invincibilityTime - seconds);
        float saturatedTime = CurrentHunger == MaxHunger ? Mathf.Min(seconds, HungerSaturationSeconds) : 0f;
        HungerSaturationSeconds -= saturatedTime;

        // The drain effect expires in simulation time, even while saturation blocks hunger loss.
        float effectTime = Mathf.Min(seconds, HungerDrainSeconds);
        float modifiedDrainTime = Mathf.Max(0f, effectTime - saturatedTime);
        int interval = Mathf.Max(1, HungerTickTimeGate);
        int previousHunger = CurrentHunger;
        int previousHealth = CurrentHealth;
        AdvanceHunger(modifiedDrainTime, HungerDrainMultiplier, interval);
        AdvanceHunger(seconds - saturatedTime - modifiedDrainTime, 1f, interval);
        HungerDrainSeconds -= effectTime;
        if (HungerDrainSeconds == 0f) HungerDrainMultiplier = 1f;

        if (!simpleHunger && (CurrentHunger != previousHunger || CurrentHealth != previousHealth)) RefreshHud();
    }

    private void AdvanceHunger(float seconds, float multiplier, int interval)
    {
        if (seconds <= 0f || dead) return;
        if (CurrentHunger > 0)
        {
            if (multiplier <= 0f) return;
            float timeUntilEmpty = (CurrentHunger * (float)interval - HungerTickTime) / multiplier;
            if (seconds < timeUntilEmpty)
            {
                HungerTickTime += seconds * multiplier;
                int hungerLoss = Mathf.Min(CurrentHunger - 1, Mathf.FloorToInt(HungerTickTime / interval));
                CurrentHunger -= hungerLoss;
                HungerTickTime -= hungerLoss * interval;
                return;
            }
            CurrentHunger = 0;
            HungerTickTime = 0f;
            seconds -= timeUntilEmpty;
        }

        // A drain modifier changes hunger loss, not the rate of HP loss once hunger is empty.
        HungerTickTime += seconds;
        int damage = Mathf.FloorToInt(HungerTickTime / interval);
        HungerTickTime -= damage * interval;
        CurrentHealth = Mathf.Max(0, CurrentHealth - damage);
        dead = CurrentHealth == 0;
        if (!simpleHunger) RefreshHud();
    }

    public void ApplyHungerDrain(float multiplier, float durationSeconds)
    {
        if (dead || simpleHunger) return;
        if (multiplier < 0f || float.IsNaN(multiplier) || float.IsInfinity(multiplier))
            throw new ArgumentOutOfRangeException(nameof(multiplier));
        if (durationSeconds <= 0f || float.IsNaN(durationSeconds) || float.IsInfinity(durationSeconds))
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));

        HungerDrainMultiplier = multiplier;
        HungerDrainSeconds = durationSeconds;
    }

    public bool TryEat(InventorySlot slot)
    {
        if (dead || simpleHunger || slot == null || slot.IsEmpty || !slot.block.IsFood) return false;
        BlockData food = slot.block;
        bool hasDrainEffect = food.hungerDrainDuration > 0f && food.hungerDrainMultiplier != 1f;
        if (CurrentHunger >= MaxHunger && food.hungerSaturationBonus <= HungerSaturationSeconds && !hasDrainEffect)
            return false;

        if (hasDrainEffect) ApplyHungerDrain(food.hungerDrainMultiplier, food.hungerDrainDuration);
        HungerSaturationSeconds = Mathf.Max(HungerSaturationSeconds, food.hungerSaturationBonus);
        if (--slot.count <= 0) slot.Clear();
        GainHunger(food.hungerRestored);
        return true;
    }

    public void RefreshHud() { OnPlayerDamaged?.Invoke(); }

    public ColonySave.Vitals CaptureState() => new ColonySave.Vitals
    {
        health = CurrentHealth, maxHealth = MaxHealth, hunger = CurrentHunger, maxHunger = MaxHunger,
        hungerInterval = HungerTickTimeGate, hungerTimer = HungerTickTime, invulnerability = _invincibilityTime,
        invulnerabilityDuration = invincibilityTime, dead = dead, targetable = targetable,
        hungerSaturationSeconds = HungerSaturationSeconds, hungerDrainSeconds = HungerDrainSeconds,
        hungerDrainMultiplier = HungerDrainMultiplier
    };

    public void RestoreState(ColonySave.Vitals state)
    {
        if (state == null || state.maxHealth <= 0) return;
        MaxHealth = simpleHunger ? Mathf.Min(state.maxHealth, PreyHealthCap) : state.maxHealth;
        CurrentHealth = Mathf.Clamp(state.health, 0, MaxHealth);
        MaxHunger = Mathf.Max(1, state.maxHunger);
        CurrentHunger = Mathf.Clamp(state.hunger, 0, MaxHunger);
        HungerTickTimeGate = state.hungerInterval > 0 ? state.hungerInterval : HungerTickTimeGate;
        HungerTickTime = Mathf.Clamp(state.hungerTimer, 0f, Mathf.Max(1, HungerTickTimeGate));
        _invincibilityTime = state.invulnerability;
        invincibilityTime = state.invulnerabilityDuration;
        dead = state.dead || CurrentHealth == 0;
        targetable = state.targetable;
        HungerSaturationSeconds = simpleHunger ? 0f : Mathf.Max(0f, state.hungerSaturationSeconds);
        HungerDrainSeconds = simpleHunger ? 0f : Mathf.Max(0f, state.hungerDrainSeconds);
        HungerDrainMultiplier = HungerDrainSeconds > 0f ? Mathf.Max(0f, state.hungerDrainMultiplier) : 1f;
    }

    public void TakeDamage(int damage)
    {
        if (_invincibilityTime <= 0 && !dead)
        {
            CurrentHealth = Mathf.Clamp(CurrentHealth - damage, 0, MaxHealth);
            _invincibilityTime = invincibilityTime;
            dead = CurrentHealth == 0;
            if (!simpleHunger) RefreshHud();
        }
    }

    public void HealDamage(int Health)
    {
        if (dead) return;

        CurrentHealth = Mathf.Clamp(CurrentHealth + Health, 0, MaxHealth);
        if (!simpleHunger) RefreshHud();
    }

    public void GainHunger(int Hunger)
    {
        if (dead) return;

        CurrentHunger = Mathf.Clamp(CurrentHunger + Hunger, 0, MaxHunger);
        if (CurrentHunger == MaxHunger) HungerTickTime = 0f;
        if (!simpleHunger) RefreshHud();
    }
}