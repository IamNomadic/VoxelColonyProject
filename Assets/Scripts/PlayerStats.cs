
using System;
using UnityEngine;

public class PlayerStats : MonoBehaviour
{
    public int CurrentHunger = 100;
    public int MaxHunger = 100;
    public int HungerTickTimeGate = 5;
    [SerializeField] float HungerTickTime;

    public int MaxHealth = 100;
    public int CurrentHealth = 100;

    public float invincibilityTime = 0.5f;
    private float _invincibilityTime;

    public bool dead;
    public bool targetable;
    bool Starving;
    bool OutOfHunger = false;

    public static event Action OnPlayerDamaged;

    private void Awake()
    {
        OutOfHunger = false;
        _invincibilityTime = invincibilityTime;
        CurrentHealth = MaxHealth;
        CurrentHunger = MaxHunger;
    }

    public void Update()
    {
        if (GameModeController.IsWorldPauseOpen || SimulationClock.Instance == null || dead) return;

        float simDelta = SimulationClock.Instance.SimulationDeltaTime;

        if (OutOfHunger == false || Starving == true)
        {
            HungerTickTime += simDelta;
        }

        if (HungerTickTime >= HungerTickTimeGate)
        {
            HungerTickTime = 0;
            CurrentHunger = Mathf.Max(0, CurrentHunger - 1);
            if (Starving)
            {
                TakeDamage(1);
            }
            OnPlayerDamaged?.Invoke();
        }

        if (CurrentHealth > MaxHealth) CurrentHealth = MaxHealth;
        if (CurrentHunger > MaxHunger) CurrentHunger = MaxHunger;

        if (CurrentHunger <= 0)
        {
            OutOfHunger = true;
            Starving = true;
        }
        else if (CurrentHunger > 0)
        {
            OutOfHunger = false;
            Starving = false;
        }

        if (_invincibilityTime > 0)
        {
            _invincibilityTime -= simDelta;
        }
    }

    public void RefreshHud() { OnPlayerDamaged?.Invoke(); }

    public ColonySave.Vitals CaptureState() => new ColonySave.Vitals
    {
        health = CurrentHealth, maxHealth = MaxHealth, hunger = CurrentHunger, maxHunger = MaxHunger,
        hungerInterval = HungerTickTimeGate, hungerTimer = HungerTickTime, invulnerability = _invincibilityTime,
        invulnerabilityDuration = invincibilityTime, dead = dead, targetable = targetable
    };

    public void RestoreState(ColonySave.Vitals state)
    {
        if (state == null || state.maxHealth <= 0) return;
        CurrentHealth = state.health;
        MaxHealth = state.maxHealth;
        CurrentHunger = state.hunger;
        MaxHunger = state.maxHunger;
        HungerTickTimeGate = state.hungerInterval;
        HungerTickTime = state.hungerTimer;
        _invincibilityTime = state.invulnerability;
        invincibilityTime = state.invulnerabilityDuration;
        dead = state.dead;
        targetable = state.targetable;
        OutOfHunger = Starving = CurrentHunger <= 0;
    }

    public void TakeDamage(int damage)
    {
        if (_invincibilityTime <= 0 && !dead)
        {
            CurrentHealth -= damage;
            OnPlayerDamaged?.Invoke();
            _invincibilityTime = invincibilityTime;

            if (CurrentHealth <= 0)
            {
                dead = true;
            }
        }
    }

    public void HealDamage(int Health)
    {
        if (dead) return;

        CurrentHealth += Health;
        OnPlayerDamaged?.Invoke();
    }

    public void GainHunger(int Hunger)
    {
        if (dead) return;

        CurrentHunger += Hunger;
        OnPlayerDamaged?.Invoke();
    }
}