using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using DOL.Events;
using DOL.GS;
using DOL.GS.PacketHandler;
using DOL.Language;

namespace DOL.AI.Brain
{
    /// <summary>
    /// A brain for the necromancer pets.
    /// </summary>
    public class NecromancerPetBrain : ControlledMobBrain
    {
        public NecromancerPetBrain(GameLiving owner) : base(owner) { }

        /// <summary>
        /// Brain main loop.
        /// </summary>
        public override void Think()
        {
            // Spells that were waiting for an attack round to finish are left in the queue if the pet stopped attacking in the meantime.
            if (!Body.IsCasting && (HasSpellsQueued() || HasAttackSpellsQueued()) && Body.attackComponent.weaponAction?.IsAttackRoundFinished != false)
                CheckSpellQueue();

            RefundLostSpells();
            CheckTether();
            FSM.Think();
        }

        public override bool Stop()
        {
            if (!base.Stop())
                return false;

            // The pet must not be able to cast what is about to be refunded.
            Body.castingComponent.ClearSpellHandlers();
            Body.castingComponent.ClearStartSkillRequests();
            ClearAttackSpellQueue();

            foreach (Spell spell in _orderedSpells.Keys)
                RefundSpell(spell, "AI.Brain.Necromancer.SpellNotCast", Body.Name, spell.Name);

            return true;
        }

        public override void Attack(GameObject target)
        {
            if (m_orderAttackTarget == null && !Body.InCombat)
                ClearAttackSpellQueue();

            base.Attack(target);
        }

        public override bool CanSpellStillBeCastOnTarget(Spell spell, GameLiving target)
        {
            return true;
        }

        public override void Disengage()
        {
            base.Disengage();
            ClearAttackSpellQueue();
        }

        #region Events

        public void OnOwnerFinishPetSpellCast(Spell spell, SpellLine spellLine, GameLiving target, int powerSpent)
        {
            _orderedSpells[spell] = new(target, powerSpent);

            if (Body.IsCasting)
                MessageToOwner(LanguageMgr.GetTranslation((Owner as GamePlayer).Client.Account.Language, "AI.Brain.Necromancer.CastSpellAfterAction", Body.Name), eChatType.CT_System, Owner as GamePlayer);

            if (spell.IsInstantCast)
                AddToAttackSpellQueue(spell, spellLine, target);
            else
                AddToSpellQueue(spell, spellLine, target);

            // Immediately try to cast.
            CheckSpellQueue();
        }

        public void OnPetBeginCast(Spell spell, SpellLine spellLine)
        {
            DebugMessageToOwner($"Now casting '{spell}'");

            // This message is for spells from the spell queue only, so suppress it for insta cast buffs coming from the pet itself.
            if (spellLine.Name != NecromancerPet.PetInstaSpellLine)
            {
                Owner.Notify(GameLivingEvent.CastStarting, Body, new CastingEventArgs(Body.CurrentSpellHandler));
                MessageToOwner(LanguageMgr.GetTranslation((Owner as GamePlayer).Client.Account.Language, "AI.Brain.Necromancer.PetCastingSpell", Body.Name), eChatType.CT_System, Owner as GamePlayer);
            }
        }

        /// <summary>
        /// Process events.
        /// </summary>
        public override void Notify(DOLEvent e, object sender, EventArgs args)
        {
            base.Notify(e, sender, args);

            if (e == GameLivingEvent.CastFailed)
            {
                // Tell owner why cast has failed.
                switch ((args as CastFailedEventArgs).Reason)
                {
                    case CastFailedEventArgs.Reasons.TargetTooFarAway:
                        if (RefundSpell((args as CastFailedEventArgs).SpellHandler.Spell, "AI.Brain.Necromancer.ServantFarAwayToCast"))
                            break;

                        MessageToOwner(LanguageMgr.GetTranslation((Owner as GamePlayer).Client.Account.Language, 
                            "AI.Brain.Necromancer.ServantFarAwayToCast"), eChatType.CT_SpellResisted, Owner as GamePlayer);
                        break;

                    case CastFailedEventArgs.Reasons.NotEnoughPower:
                        TryRemoveSpellFromQueue(out _);
                        MessageToOwner(LanguageMgr.GetTranslation((Owner as GamePlayer).Client.Account.Language,
                            "AI.Brain.Necromancer.NoPower", Body.Name), eChatType.CT_SpellResisted, Owner as GamePlayer);
                        break;
                }
            }
            else if (e == GameLivingEvent.AttackFinished)
                Owner.Notify(GameLivingEvent.AttackFinished, Owner, args);
        }

        #endregion

        #region Ordered Spells

        // Spells the owner spent power on, until the pet either casts or loses them.
        // `Skill` compares by ID, but two orders of the same spell must stay separate.
        private readonly ConcurrentDictionary<Spell, OrderedSpell> _orderedSpells = new(ReferenceEqualityComparer.Instance);

        private readonly record struct OrderedSpell(GameLiving Target, int PowerSpent);

        public void OnSpellCast(Spell spell)
        {
            _orderedSpells.TryRemove(spell, out _);
        }

        public void OnSpellReplaced(Spell spell)
        {
            RefundSpell(spell, "AI.Brain.Necromancer.SpellNoLongerInQueue", spell.Name, Body.Name);
        }

        /// <summary>
        /// Gives the power spent on a spell back to the owner and tells them why. Must only be called if the pet can no longer cast it.
        /// </summary>
        /// <returns>False if the spell wasn't ordered by the owner, or was already cast or refunded.</returns>
        public bool RefundSpell(Spell spell, string reasonTranslationId, params ReadOnlySpan<object> args)
        {
            if (!_orderedSpells.TryRemove(spell, out OrderedSpell orderedSpell))
                return false;

            if (!Owner.IsAlive)
                return true;

            GamePlayer playerOwner = Owner as GamePlayer;
            string message = LanguageMgr.GetTranslation(playerOwner.Client.Account.Language, reasonTranslationId, args);
            int powerReturned = Owner.ChangeMana(Owner, eManaChangeType.Spell, orderedSpell.PowerSpent);

            if (powerReturned > 0)
                message += $" {LanguageMgr.GetTranslation(playerOwner.Client.Account.Language, "AI.Brain.Necromancer.PowerReturned", powerReturned)}";

            MessageToOwner(message, eChatType.CT_SpellResisted, playerOwner);
            return true;
        }

        /// <summary>
        /// Refunds every spell that is no longer held by either a queue or the casting component. This covers all the ways a cast can fail.
        /// The value returned by <see cref="CastSpell"/> can't be used for this, since it can be false when a LoS check is pending.
        /// </summary>
        private void RefundLostSpells()
        {
            foreach ((Spell spell, OrderedSpell orderedSpell) in _orderedSpells)
            {
                if (IsQueued(m_spellQueue, spell) || IsQueued(m_attackSpellQueue, spell) || Body.castingComponent.IsSpellPending(spell))
                    continue;

                string reasonTranslationId;

                if (!IsValidTarget(spell, orderedSpell.Target))
                    reasonTranslationId = "AI.Brain.Necromancer.SpellTargetLost";
                else if (Body.IsCrowdControlled || Body.IsSilenced)
                    reasonTranslationId = "AI.Brain.Necromancer.PetUnableToCast";
                else
                    reasonTranslationId = "AI.Brain.Necromancer.SpellNotCast";

                RefundSpell(spell, reasonTranslationId, Body.Name, spell.Name);
            }

            static bool IsQueued(ConcurrentQueue<SpellQueueEntry> queue, Spell spell)
            {
                foreach (SpellQueueEntry entry in queue)
                {
                    if (ReferenceEquals(entry.Spell, spell))
                        return true;
                }

                return false;
            }
        }

        #endregion

        #region Spell Queue

        /// <summary>
        /// See if there are any spells queued up and if so, get the first one
        /// and cast it.
        /// </summary>
        public bool CheckSpellQueue()
        {
            // Only start casting if the pet has finished his attack round.
            // This will be false most of the time, unless called from the attack component directly.
            if (Body.attackComponent.weaponAction?.IsAttackRoundFinished == false)
            {
                MessageToOwner(LanguageMgr.GetTranslation((Owner as GamePlayer).Client.Account.Language, "AI.Brain.Necromancer.CastSpellAfterAction", Body.Name), eChatType.CT_System, Owner as GamePlayer);
                return false;
            }

            // Check the attack spell queue before casting spells.
            // This allows instant spells such as FP to be activated first.
            if (!Body.IsCasting)
                CheckAttackSpellQueue();

            return TryRemoveSpellFromQueue(out SpellQueueEntry entry) && CastSpell(entry.Spell, entry.SpellLine, entry.Target, true);
        }

        /// <summary>
        /// See if there are any spells queued up and if so, get the first one and cast it.
        /// </summary>
        public void CheckAttackSpellQueue()
        {
            int spellsQueued = m_attackSpellQueue.Count;

            for (int i = 0; i < spellsQueued && TryRemoveSpellFromAttackQueue(out SpellQueueEntry entry); i++)
                CastSpell(entry.Spell, entry.SpellLine, entry.Target, true);
        }

        /// <summary>
        /// Try to cast a spell, returning true if the spell started to cast.
        /// </summary>
        /// <returns>Whether or not the spell started to cast.</returns>
        private bool CastSpell(Spell spell, SpellLine line, GameObject target, bool checkLos)
        {
            GameLiving spellTarget = target as GameLiving;

            if (IsValidTarget(spell, spellTarget))
            {
                if (spell.CastTime > 0)
                    Body.attackComponent.StopAttack();

                Body.TargetObject = spellTarget;
                return Body.CastSpell(spell, line, checkLos);
            }
            else
            {
                DebugMessageToOwner("Invalid target for spell '" + spell.Name + "'");
                return false;
            }
        }

        private static bool IsValidTarget(Spell spell, GameLiving target)
        {
            // Target must be alive, or this is a self spell, or this is a pbaoe spell.
            return target?.IsAlive == true || spell.Target is eSpellTarget.SELF || spell.Range == 0;
        }

        /// <summary>
        /// This class holds a single entry for the spell queue.
        /// </summary>
        private class SpellQueueEntry
        {
            public Spell Spell { get; }
            public SpellLine SpellLine { get; }
            public GameLiving Target { get; }

            public SpellQueueEntry(Spell spell, SpellLine spellLine, GameLiving target)
            {
                Spell = spell;
                SpellLine = spellLine;
                Target = target;
            }

            public SpellQueueEntry(SpellQueueEntry entry) : this(entry.Spell, entry.SpellLine, entry.Target) { }
        }

        private ConcurrentQueue<SpellQueueEntry> m_spellQueue = new();
        private ConcurrentQueue<SpellQueueEntry> m_attackSpellQueue = new();

        public void ClearSpellQueue()
        {
            m_spellQueue.Clear();
        }

        public void ClearAttackSpellQueue()
        {
            m_attackSpellQueue.Clear();
        }

        /// <summary>
        /// Whether or not any spells are queued.
        /// </summary>
        public bool HasSpellsQueued()
        {
            return !m_spellQueue.IsEmpty;
        }

        /// <summary>
        /// Whether or not any spells are queued.
        /// </summary>
        public bool HasAttackSpellsQueued()
        {
            return !m_attackSpellQueue.IsEmpty;
        }

        /// <summary>
        /// Removes the spell that is first in the queue.
        /// </summary>
        private bool TryRemoveSpellFromQueue(out SpellQueueEntry spellQueueEntry)
        {
            if (!m_spellQueue.TryDequeue(out spellQueueEntry))
                return false;

            DebugMessageToOwner(string.Format("Removing spell '{0}' from the start of the queue", spellQueueEntry.Spell.Name));
            return true;
        }

        /// <summary>
        /// Removes the spell that is first in the queue.
        /// </summary>
        private bool TryRemoveSpellFromAttackQueue(out SpellQueueEntry spellQueueEntry)
        {
            if (!m_attackSpellQueue.TryDequeue(out spellQueueEntry))
                return false;

            DebugMessageToOwner(string.Format("Removing spell '{0}' from the start of the queue", spellQueueEntry.Spell.Name));
            return true;
        }

        /// <summary>
        /// Add a spell to the queue. If there are already 2 spells in the
        /// queue, remove the spell that the pet would cast next.
        /// </summary>
        /// <param name="spell">The spell to add.</param>
        /// <param name="spellLine">The spell line the spell is in.</param>
        /// <param name="target">The target to cast the spell on.</param>
        private void AddToSpellQueue(Spell spell, SpellLine spellLine, GameLiving target)
        {
            SpellQueueEntry spellQueueEntry = null;

            while (m_spellQueue.Count >= 2)
                m_spellQueue.TryDequeue(out spellQueueEntry);

            if (spellQueueEntry != null)
                OnSpellReplaced(spellQueueEntry.Spell);

            DebugMessageToOwner(string.Format("Adding spell '{0}' to the end of the queue", spell.Name));
            m_spellQueue.Enqueue(new SpellQueueEntry(spell, spellLine, target));
        }

        /// <summary>
        /// Add a spell to the queue. If there are already 2 spells in the
        /// queue, remove the spell that the pet would cast next.
        /// </summary>
        /// <param name="spell">The spell to add.</param>
        /// <param name="spellLine">The spell line the spell is in.</param>
        /// <param name="target">The target to cast the spell on.</param>
        private void AddToAttackSpellQueue(Spell spell, SpellLine spellLine, GameLiving target)
        {
            SpellQueueEntry spellQueueEntry = null;

            while (m_attackSpellQueue.Count >= 2)
                m_attackSpellQueue.TryDequeue(out spellQueueEntry);

            if (spellQueueEntry != null)
                OnSpellReplaced(spellQueueEntry.Spell);

            DebugMessageToOwner(string.Format("Adding spell '{0}' to the end of the queue", spell.Name));
            m_attackSpellQueue.Enqueue(new SpellQueueEntry(spell, spellLine, target));
        }

        #endregion

        #region Tether

        private const int SOFT_TETHER_RANGE = 1500;
        private const int HARD_TETHER_RANGE = 2000;
        private TetherTimer _tetherTimer = null;

        private void CheckTether()
        {
            // Check if pet is past hard tether range. If so, cut it right away.
            if (!Body.IsWithinRadius(Owner, HARD_TETHER_RANGE))
            {
                _tetherTimer?.Stop();
                (Body as NecromancerPet).CutTether();
                return;
            }

            // Check if pet is out of soft tether range.
            if (!Body.IsWithinRadius(Owner, SOFT_TETHER_RANGE))
                _tetherTimer ??= new(Body as NecromancerPet);
            else
            {
                if (_tetherTimer != null)
                {
                    // Pet is back in range, stop the timer.
                    _tetherTimer.OnReturnWithinRange();
                    _tetherTimer = null;
                }
            }
        }

        /// <summary>
        /// Timer for pet out of tether range.
        /// </summary>
        private class TetherTimer : ECSGameTimerWrapperBase
        {
            private NecromancerPet _pet;
            private GamePlayer _playerOwner;
            public int SecondsRemaining { get; set; } = 10;

            public TetherTimer(NecromancerPet pet) : base(pet)
            {
                _pet = pet;
                _playerOwner = pet.Owner as GamePlayer;
                Start(0);
            }

            protected override int OnTick(ECSGameTimer timer)
            {
                if (SecondsRemaining > 0)
                {
                    // Pet past its tether, update effect icon (remaining time) and send warnings to owner at t = 10 seconds and t = 5 seconds.
                    SetShadeIconRemainingTime(SecondsRemaining);

                    if (_playerOwner != null)
                    {
                        if (SecondsRemaining == 10)
                            MessageToOwner(LanguageMgr.GetTranslation(_playerOwner.Client.Account.Language, "AI.Brain.Necromancer.PetTooFarBeLostSecIm", SecondsRemaining), eChatType.CT_System, _playerOwner);
                        else if (SecondsRemaining == 5)
                            MessageToOwner(LanguageMgr.GetTranslation(_playerOwner.Client.Account.Language, "AI.Brain.Necromancer.PetTooFarBeLostSec", SecondsRemaining), eChatType.CT_System, _playerOwner);
                    }

                    SecondsRemaining -= 1;
                    return 1000;
                }

                Stop();

                if (_playerOwner != null)
                    MessageToOwner(LanguageMgr.GetTranslation(_playerOwner.Client.Account.Language, "AI.Brain.Necromancer.HaveLostBondToPet"), eChatType.CT_System, _playerOwner);

                _pet.CutTether();
                return 0;
            }

            public void OnReturnWithinRange()
            {
                SetShadeIconRemainingTime(-1);
                Stop();
            }

            private void SetShadeIconRemainingTime(int duration)
            {
                if (_playerOwner == null)
                    return;

                if (EffectListService.GetEffectOnTarget(_playerOwner, eEffect.Shade) is not NecromancerShadeECSGameEffect shadeEffect)
                    return;

                shadeEffect.SetTetherTimer(duration);
                shadeEffect.NeedsClientUpdate = true;
                int effectsCount = 1;
                _playerOwner.Out.SendUpdateIcons(ref effectsCount);
            }
        }

        /// <summary>
        /// Send a message to the shade.
        /// </summary>
        public static void MessageToOwner(string message, eChatType chatType, GamePlayer owner)
        {
            if ((owner != null) && (message.Length > 0))
                owner.Out.SendMessage(message, chatType, eChatLoc.CL_SystemWindow);
        }

        /// <summary>
        /// For debugging purposes only.
        /// </summary>
        private void DebugMessageToOwner(string message)
        {
            if (GS.ServerProperties.Properties.ENABLE_DEBUG)
            {
                long tick = GameLoop.GameLoopTime;
                long seconds = tick / 1000;
                long minutes = seconds / 60;

                MessageToOwner(string.Format("[{0:00}:{1:00}.{2:000}] {3}", minutes % 60, seconds % 60, tick % 1000, message), eChatType.CT_Staff, Owner as GamePlayer);
            }
        }

        #endregion
    }
}
