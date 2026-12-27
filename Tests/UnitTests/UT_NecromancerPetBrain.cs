using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using DOL.AI;
using DOL.AI.Brain;
using DOL.Database;
using DOL.Events;
using DOL.GS.Effects;
using DOL.GS.PacketHandler;
using DOL.GS.PlayerClass;
using DOL.GS.PropertyCalc;
using DOL.GS.ServerProperties;
using DOL.GS.ServerRules;
using DOL.GS.Spells;
using DOL.Language;
using NUnit.Framework;

namespace DOL.GS.Tests
{
    // Runs the pet's real brain and casting component. The client's LoS check replies and the effect of the spells are replaced.
    [TestFixture, NonParallelizable]
    public class UT_NecromancerPetBrain
    {
        private const int MAX_MANA = 100;
        private const int SPELL_COST = 12; // For a power of 10, without a focus staff.
        private const int SUB_SPELL_ID = 987100;

        private static readonly SpellLine _spellLine = new("Deathsight", "Deathsight", "Deathsight", true);

        private GameServer _previousServer;
        private object _previousTranslations;
        private string _previousLanguage;
        private long _previousTime;
        private int _previousLosCheckTimeout;
        private TestRegion _region;
        private TestPlayer _owner;
        private TestPet _pet;
        private TestTarget _target;
        private NecromancerPetBrain _brain;
        private PacketLib _packetLib;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            TestGameServer.InitializeGameObject();
        }

        [SetUp]
        public void SetUp()
        {
            _previousServer = GameServer.Instance;
            _previousTranslations = Translations.GetValue(null);
            _previousLanguage = Properties.SERV_LANGUAGE;
            _previousTime = GameLoop.GameLoopTime;
            _previousLosCheckTimeout = Properties.LOS_CHECK_TIMEOUT;

            ServiceObjectStore.Init();
            GameServer.LoadTestDouble(new TestServer());
            Translations.SetValue(null, Activator.CreateInstance(Translations.PropertyType)); // Messages are then made of the translation keys.
            Properties.SERV_LANGUAGE = "EN";
            Properties.LOS_CHECK_TIMEOUT = 1500;
            SetTime(100000);

            var spellHandlers = (ConcurrentDictionary<eSpellType, Func<GameLiving, Spell, SpellLine, ISpellHandler>>)
                typeof(ScriptMgr).GetField("_spellHandlerConstructorCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            spellHandlers[eSpellType.DirectDamage] = static (caster, spell, line) => new TestSpellHandler(caster, spell, line);
            TestSpellHandler.Cast.Clear();
            TestSpellHandler.OnCast = null;

            _region = new();
            _owner = CreateLiving<TestPlayer>(1);
            _pet = CreateLiving<TestPet>(2);
            _target = CreateLiving<TestTarget>(3);

            GameClient client = (GameClient) RuntimeHelpers.GetUninitializedObject(typeof(GameClient));
            SetField(typeof(GameClient), client, "<Account>k__BackingField", new DbAccount { Name = "test", Language = "EN" });
            SetField(typeof(GameClient), client, "<ClientState>k__BackingField", GameClient.eClientState.Playing);
            _owner.TestClient = client;
            _owner.TestOut = DispatchProxy.Create<IPacketLib, PacketLib>();
            _packetLib = (PacketLib) (object) _owner.TestOut;
            _owner.Mana = MAX_MANA;

            _brain = new(_owner) { Body = _pet, FSM = new() };
            SetField(typeof(GameNPC), _pet, "m_ownBrain", _brain);
            _owner.ControlledBrain = _brain;
        }

        [TearDown]
        public void TearDown()
        {
            SpellIndex.Clear();
            ScriptMgr.ClearSpellHandlerCache();
            Properties.LOS_CHECK_TIMEOUT = _previousLosCheckTimeout;
            Properties.SERV_LANGUAGE = _previousLanguage;
            Translations.SetValue(null, _previousTranslations);
            GameServer.LoadTestDouble(_previousServer);
            SetTime(_previousTime);
        }

        [TestCase(3.0)]
        [TestCase(0.0)]
        public void Order_ShouldNotBeRefunded_WhenSpellIsCast(double castTime)
        {
            Order(1, castTime);
            _brain.Think();
            ReplyToLosChecks(LosCheckResponse.True);
            _brain.Think();
            FinishCast();
            _brain.Think();
            StopBrain();

            Assert.That(TestSpellHandler.Cast, Is.EqualTo(new[] { 1 }));
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - SPELL_COST));
            Assert.That(_packetLib.Refunds, Is.Empty);
        }

        [Test]
        public void Order_ShouldNotBeRefunded_WhenSpellReleasesPet()
        {
            TestSpellHandler.OnCast = StopBrain;
            Order(1);
            ReplyToLosChecks(LosCheckResponse.True);
            FinishCast();

            Assert.That(TestSpellHandler.Cast, Is.EqualTo(new[] { 1 }));
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - SPELL_COST));
        }

        [TestCase(3.0)]
        [TestCase(0.0)]
        public void Order_ShouldBeRefundedAndNotBlockNextOne_WhenTargetIsDead(double castTime)
        {
            _target.Dead = true;
            Order(1, castTime);
            _brain.Think();
            AssertRefundedOnce("SpellTargetLost");

            _target.Dead = false;
            Order(2, castTime);
            ReplyToLosChecks(LosCheckResponse.True);
            FinishCast();
            Assert.That(TestSpellHandler.Cast, Is.EqualTo(new[] { 2 }));
        }

        [TestCase(3.0)]
        [TestCase(0.0)]
        public void Order_ShouldBeRefunded_WhenTargetIsNotInLos(double castTime)
        {
            Order(1, castTime);
            ReplyToLosChecks(LosCheckResponse.False);

            Assert.That(_packetLib.Messages, Has.Count.EqualTo(1));
            AssertRefundedOnce("PetCantSeeTarget");
        }

        [Test]
        public void Order_ShouldBeRefundedAndNeverCast_WhenLosCheckIsNotAnswered()
        {
            Order(1);
            SetTime(GameLoop.GameLoopTime + Properties.LOS_CHECK_TIMEOUT);
            _brain.Think();
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - SPELL_COST), "Still waiting for the reply");

            SetTime(GameLoop.GameLoopTime + 5000);
            _brain.Think();
            AssertRefundedOnce("SpellNotCast");

            ReplyToLosChecks(LosCheckResponse.True);
            FinishCast();
            Assert.That(TestSpellHandler.Cast, Is.Empty);
        }

        [Test]
        public void Order_ShouldBeRefunded_WhenPetIsMezzed()
        {
            _pet.IsMezzed = true;
            Order(1);
            ReplyToLosChecks(LosCheckResponse.True);
            _brain.Think();

            AssertRefundedOnce("PetUnableToCast");
        }

        [Test]
        public void Order_ShouldBeRefunded_WhenTargetIsOutOfRange()
        {
            _target.X = 5000;
            Order(1);
            ReplyToLosChecks(LosCheckResponse.True);
            FinishCast();

            Assert.That(_packetLib.Messages, Has.Count.EqualTo(1));
            AssertRefundedOnce("ServantFarAwayToCast");
        }

        [Test]
        public void Order_ShouldBeRefunded_WhenCastIsInterrupted()
        {
            Order(1);
            ReplyToLosChecks(LosCheckResponse.True);
            _pet.castingComponent.Tick();
            _brain.Think();
            Assert.That(_pet.IsCasting);
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - SPELL_COST), "Still casting");

            _pet.StopCurrentSpellcast();
            _brain.Think();
            AssertRefundedOnce("SpellNotCast");
        }

        [Test]
        public void Order_ShouldReplaceNextSpell_WhenPetIsCasting()
        {
            for (int i = 1; i <= 3; i++)
            {
                Order(i);
                ReplyToLosChecks(LosCheckResponse.True);
                _pet.castingComponent.Tick();
                _brain.Think();
            }

            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - 2 * SPELL_COST));
            Assert.That(_packetLib.Refunds, Has.Count.EqualTo(1));
            Assert.That(_packetLib.Refunds[0], Does.Contain("SpellNoLongerInQueue"));

            FinishCast();
            FinishCast();
            Assert.That(TestSpellHandler.Cast, Is.EqualTo(new[] { 1, 3 }));
        }

        [TestCase(3.0)]
        [TestCase(0.0)]
        public void Orders_ShouldStayQueued_WhenAttackRoundIsNotFinished(double castTime)
        {
            StartAttackRound();
            Order(1, castTime);
            Order(2, castTime);
            Assert.That(_packetLib.Messages, Has.Count.EqualTo(2));
            _brain.Think();
            Assert.That(_packetLib.Messages, Has.Count.EqualTo(2), "Not repeated");
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - 2 * SPELL_COST));

            Order(3, castTime);
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - 2 * SPELL_COST));
            Assert.That(_packetLib.Refunds, Has.Count.EqualTo(1));
            Assert.That(_packetLib.Refunds[0], Does.Contain("SpellNoLongerInQueue"));

            // The attack component does this when the pet stops attacking.
            _pet.attackComponent.weaponAction = null;

            for (int i = 0; i < 2; i++)
            {
                _brain.Think();
                ReplyToLosChecks(LosCheckResponse.True);
                FinishCast();
            }

            Assert.That(TestSpellHandler.Cast, Is.EqualTo(new[] { 2, 3 }));
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - 2 * SPELL_COST));
        }

        [Test]
        public void InstantOrder_ShouldBeCastOnce_WhenPreviousLosCheckFailed()
        {
            _pet.TargetObject = _target;
            Order(1, 0);
            ReplyToLosChecks(LosCheckResponse.False);
            Order(2, 0);

            for (int i = 0; i < 2; i++)
            {
                ReplyToLosChecks(LosCheckResponse.True);
                FinishCast();
                _brain.CheckSpellQueue();
            }

            Assert.That(TestSpellHandler.Cast, Is.EqualTo(new[] { 2 }));
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - SPELL_COST));
        }

        [Test]
        public void Orders_ShouldBeRefundedSeparately_WhenSpellIsTheSame()
        {
            Order(1);
            Order(1);
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - 2 * SPELL_COST));

            ReplyToLosChecks(LosCheckResponse.False);
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA));
            Assert.That(_packetLib.Refunds, Has.Count.EqualTo(2));
            Assert.That(_packetLib.Messages, Has.Count.EqualTo(2));
        }

        [Test]
        public void Orders_ShouldBeRefundedOnceAndNeverCast_WhenBrainStops()
        {
            Order(1);
            ReplyToLosChecks(LosCheckResponse.True);
            _pet.castingComponent.Tick();
            StartAttackRound();
            Order(2);
            Order(3, 0);

            StopBrain();
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA));
            Assert.That(_packetLib.Refunds, Has.Count.EqualTo(3));

            _pet.attackComponent.weaponAction = null;
            _brain.CheckSpellQueue();
            ReplyToLosChecks(LosCheckResponse.True);
            FinishCast();
            _brain.Think();
            Assert.That(TestSpellHandler.Cast, Is.Empty);
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA));
        }

        [TestCase(3)]
        [TestCase(0)]
        public void Order_ShouldBeRefundedAndNeverCast_WhenBrainStopsBeforeCastStarts(double castTime)
        {
            Order(1, castTime);
            ReplyToLosChecks(LosCheckResponse.True);
            StopBrain();
            FinishCast();
            Assert.That(TestSpellHandler.Cast, Is.Empty);
            AssertRefundedOnce("SpellNotCast");
        }

        [Test]
        public void Order_ShouldKeepCastingComponentRegistered_WhenAddedWhileItIsStopping()
        {
            TestCastingComponent castingComponent = new(_pet);
            _pet.castingComponent = castingComponent;
            ((GameLiving) _pet).castingComponent = castingComponent;
            castingComponent.ServiceObjectId.Register();
            ServiceObjectStore.UpdateAndGetView<CastingComponent>(GameLoop.GameLoopTime);

            // Normally done by another thread.
            castingComponent.OnStop = () =>
            {
                castingComponent.OnStop = null;
                Order(1);
                ReplyToLosChecks(LosCheckResponse.True);
            };

            castingComponent.Tick();
            ServiceObjectStore.UpdateAndGetView<CastingComponent>(GameLoop.GameLoopTime);
            Assert.That(castingComponent.ServiceObjectId.IsRegistered);

            FinishCast();
            ServiceObjectStore.UpdateAndGetView<CastingComponent>(GameLoop.GameLoopTime);
            Assert.That(TestSpellHandler.Cast, Is.EqualTo(new[] { 1 }));
            Assert.That(castingComponent.ServiceObjectId.IsRegistered, Is.False);
        }

        [Test]
        public void Refund_ShouldBeWhatWasSpent_WhenOwnerHadLessPowerThanCost()
        {
            _owner.Mana = 5;
            Order(1);
            Assert.That(_owner.Mana, Is.Zero);

            ReplyToLosChecks(LosCheckResponse.False);
            Assert.That(_owner.Mana, Is.EqualTo(5));
        }

        [Test]
        public void Refund_ShouldBeSkipped_WhenOwnerIsDead()
        {
            Order(1);
            _owner.Dead = true;
            ReplyToLosChecks(LosCheckResponse.False);
            _owner.Dead = false;
            _brain.Think();

            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA - SPELL_COST));
        }

        [Test]
        public void SpellOfThePet_ShouldNotBeRefunded_WhenNotCast()
        {
            _owner.Mana = 50;
            _pet.TargetObject = _target;
            _pet.CastSpell(CreateSubSpell(1, 3), _spellLine, true);
            ReplyToLosChecks(LosCheckResponse.False);
            _brain.Think();

            Assert.That(_owner.Mana, Is.EqualTo(50));
            Assert.That(_packetLib.Messages, Is.EqualTo(new[] { "EN PetCantSeeTarget" }));
        }

        private static PropertyInfo Translations => typeof(LanguageMgr).GetProperty(nameof(LanguageMgr.Translations));

        private void AssertRefundedOnce(string reason)
        {
            _brain.Think();
            _brain.Think();

            Assert.That(TestSpellHandler.Cast, Is.Empty);
            Assert.That(_owner.Mana, Is.EqualTo(MAX_MANA));
            Assert.That(_packetLib.Refunds, Has.Count.EqualTo(1));
            Assert.That(_packetLib.Refunds[0], Does.Contain(reason));
        }

        // Finishes the owner's cast, which spends the power and orders the pet to cast the sub spell.
        private void Order(int id, double castTime = 3)
        {
            SpellIndex.Set(CreateSubSpell(id, castTime));

            Spell spell = new(new DbSpell
            {
                SpellID = id,
                Name = $"Order {id}",
                Type = nameof(eSpellType.PetSpell),
                Target = "Enemy",
                Range = 1500,
                Power = 10,
                SubSpellID = SUB_SPELL_ID + id
            }, 1);

            ((SpellHandler) ScriptMgr.CreateSpellHandler(_owner, spell, _spellLine)).FinishSpellCast(_target);
        }

        private static Spell CreateSubSpell(int id, double castTime)
        {
            return new(new DbSpell
            {
                SpellID = SUB_SPELL_ID + id,
                Name = $"Sub spell {id}",
                Type = nameof(eSpellType.DirectDamage),
                Target = "Enemy",
                Range = 1500,
                CastTime = castTime,
                Damage = 1
            }, 1);
        }

        private void ReplyToLosChecks(LosCheckResponse response)
        {
            for (int i = _packetLib.LosChecks.Count; i > 0; i--)
                _packetLib.LosChecks.Dequeue().HandleLosCheckResponse(_owner, response, _target.ObjectID);
        }

        private void FinishCast()
        {
            _pet.castingComponent.Tick();
            SetTime(GameLoop.GameLoopTime + 3500);
            _pet.castingComponent.Tick();
        }

        private void StartAttackRound()
        {
            WeaponAction weaponAction = (WeaponAction) RuntimeHelpers.GetUninitializedObject(typeof(WeaponAction));
            SetField(typeof(WeaponAction), weaponAction, "<AttackRoundEndTime>k__BackingField", GameLoop.GameLoopTime + 1000);
            _pet.attackComponent.weaponAction = weaponAction;
        }

        private void StopBrain()
        {
            // `Stop` ignores brains that aren't registered.
            _brain.ServiceObjectId.Register();
            Assert.That(_brain.Stop());
        }

        private T CreateLiving<T>(ushort id) where T : GameLiving
        {
            T living = (T) RuntimeHelpers.GetUninitializedObject(typeof(T));

            foreach (string field in new[] { "_changeManaLock", "_disabledSkillsLock", "_abilitiesLock" })
                SetField(typeof(GameLiving), living, field, new Lock());

            foreach (string property in new[] { nameof(GameLiving.BaseBuffBonusCategory), nameof(GameLiving.SpecBuffBonusCategory), nameof(GameLiving.ItemBonus), nameof(GameLiving.AbilityBonus), nameof(GameLiving.DebuffCategory) })
                SetField(typeof(GameLiving), living, $"<{property}>k__BackingField", new PropertyIndexer());

            SetField(typeof(GameLiving), living, "m_effects", new GameEffectList(living));
            SetField(typeof(GameLiving), living, "m_abilities", new Dictionary<string, Ability>());
            SetField(typeof(GameLiving), living, "m_disabledSkills", new Dictionary<(int, Type), (long, Skill)>());
            living.CurrentRegion = _region;
            living.ObjectState = GameObject.eObjectState.Active;
            living.castingComponent = CastingComponent.Create(living);
            living.effectListComponent = EffectListComponent.Create(living);
            living.attackComponent = new(living);
            living.styleComponent = StyleComponent.Create(living);

            if (living is GameNPC npc)
            {
                SetField(typeof(GameNPC), npc, "m_brains", new ArrayList());
                npc.castingComponent = (NpcCastingComponent) living.castingComponent;
                npc.movementComponent = new(npc);
                living.movementComponent = npc.movementComponent;
                npc.SpawnPoint = new(0, 0, 0);
            }

            _region.Set(id, living);
            return living;
        }

        private static void SetField(Type type, object target, string name, object value)
        {
            type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
        }

        private static void SetTime(long time)
        {
            typeof(GameLoop).GetProperty(nameof(GameLoop.GameLoopTime)).SetValue(null, time);
        }

        private class TestServer : TestGameServer
        {
            protected override IServerRules ServerRulesImpl { get; } = new NormalServerRules();
        }

        private class TestRegion : Region
        {
            public TestRegion() : base(new RegionData { Id = 100, Name = "Test", Description = "Test", Mobs = [] })
            {
                _objects = new GameObject[10];
            }

            public void Set(ushort id, GameObject obj)
            {
                obj.ObjectID = id;
                _objects[id - 1] = obj;
            }
        }

        private class SpellIndex : SkillBase
        {
            public static void Set(Spell spell)
            {
                m_spellIndex[spell.ID] = spell;
            }

            public static void Clear()
            {
                m_spellIndex.Clear();
            }
        }

        public class PacketLib : DispatchProxy
        {
            public List<string> Messages { get; } = [];
            public List<string> Refunds => Messages.FindAll(static message => message.Contains("PowerReturned"));
            public Queue<ILosCheckListener> LosChecks { get; } = new();

            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name is nameof(IPacketLib.SendMessage))
                    Messages.Add((string) args[0]);
                else if (method.Name is nameof(IPacketLib.SendLosCheckRequest))
                    LosChecks.Enqueue((ILosCheckListener) args[2]);

                return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
            }
        }

        private class TestPlayer : GamePlayer
        {
            public TestPlayer() : base(null, null) { }
            public GameClient TestClient { get; set; }
            public IPacketLib TestOut { get; set; }
            public bool Dead { get; set; }
            public override GameClient Client => TestClient;
            public override IPacketLib Out => TestOut;
            public override bool IsAlive => !Dead;
            public override ICharacterClass CharacterClass => new ClassNecromancer();
            public override int Mana { get; set => field = Math.Clamp(value, 0, MAX_MANA); }
            public override IControlledBrain ControlledBrain { get; set; }
            public override int GetModified(eProperty property) => 0;
            public override int GetModifiedSpecLevel(string keyName) => 1;
            public override void Notify(DOLEvent e, object sender, EventArgs args) { }
        }

        private class TestPet : NecromancerPet
        {
            public TestPet() : base(null) { }
            public override string Name => "pet";
            public override bool IsAlive => true;
            public override bool InCombat => false;
            public override int Mana => 1000;
            public override byte HealthPercent => 100;
            public override GameObject TargetObject { get; set; }
            public override short MaxSpeedBase => 200;
            public override int GetModified(eProperty property) => 100;
            public override int CalculateCastingTime(SpellHandler spellHandler) => spellHandler.Spell.CastTime;
        }

        private class TestTarget : GameNPC
        {
            public bool Dead { get; set; }
            public override string Name => "target";
            public override bool IsAlive => !Dead;
        }

        private class TestCastingComponent(GameNPC owner) : NpcCastingComponent(owner)
        {
            public Action OnStop { get; set; }

            protected override void Stop()
            {
                OnStop?.Invoke();
                base.Stop();
            }
        }

        private class TestSpellHandler(GameLiving caster, Spell spell, SpellLine spellLine) : SpellHandler(caster, spell, spellLine)
        {
            public static List<int> Cast { get; } = [];
            public static Action OnCast { get; set; }

            public override void FinishSpellCast(GameLiving target)
            {
                Cast.Add(Spell.ID - SUB_SPELL_ID);
                OnCast?.Invoke();
            }
        }
    }
}
