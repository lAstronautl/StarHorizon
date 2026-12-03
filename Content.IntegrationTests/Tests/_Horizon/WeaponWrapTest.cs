using System.Linq;
using Content.Client.Weapons.Ranged.Components;
using Content.Server._Horizon.WeaponWrap;
using Content.Shared._Horizon.WeaponWrap;
using Robust.Client.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Horizon;

/// <summary>
/// Обёртки для оружия: нанесение/снятие, синхронизация на клиент и шейдер на основном слое спрайта.
/// </summary>
[TestFixture]
public sealed class WeaponWrapTest
{
    private const string Gun = "NFWeaponRifleAssaultSm";
    private const string WrappedGun = "NFWeaponRifleAssaultSmWrapped";

    [Test]
    public async Task WrapAppliesShaderOnClient()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Dirty = true });
        var server = pair.Server;
        var client = pair.Client;
        var map = await pair.CreateTestMap();

        var sWrap = server.System<WeaponWrapSystem>();
        var protos = server.ResolveDependency<IPrototypeManager>().EnumeratePrototypes<WeaponWrapPrototype>()
            .Select(p => p.ID)
            .ToList();
        Assert.That(protos, Is.Not.Empty);

        EntityUid sGun = default;
        await server.WaitPost(() => sGun = server.EntMan.SpawnEntity(Gun, map.GridCoords));
        await pair.RunTicksSync(5);

        foreach (var wrap in protos)
        {
            await server.WaitPost(() => sWrap.SetWrap(sGun, wrap));
            await pair.RunTicksSync(5);

            await client.WaitAssertion(() =>
            {
                var cGun = pair.ToClientUid(sGun);
                var comp = client.EntMan.GetComponent<WeaponWrapComponent>(cGun);
                Assert.That(comp.Wrap?.Id, Is.EqualTo(wrap));

                var sprite = client.EntMan.GetComponent<SpriteComponent>(cGun);
                var spriteSys = client.System<SpriteSystem>();
                Assert.That(spriteSys.LayerMapTryGet((cGun, sprite), GunVisualLayers.Base, out var index, false));
                Assert.That(spriteSys.TryGetLayer((cGun, sprite), index, out var layer, false));
                // Слой Base либо рисуется из скина обёртки, либо перекрашен шейдером.
                var skinned = client.System<Content.Client._Horizon.WeaponWrap.WeaponWrapSystem>()
                    .TryGetSkin(cGun, client.ResolveDependency<IPrototypeManager>().Index<WeaponWrapPrototype>(wrap), out var skin, out _)
                    && layer!.ActualRsi == skin;
                Assert.That(skinned || layer!.Shader != null, $"Обёртка {wrap} не изменила слой Base");
            });
        }

        // Снятие обёртки возвращает исходный вид.
        await server.WaitPost(() => sWrap.SetWrap(sGun, null));
        await pair.RunTicksSync(5);
        await client.WaitAssertion(() =>
        {
            var cGun = pair.ToClientUid(sGun);
            var sprite = client.EntMan.GetComponent<SpriteComponent>(cGun);
            var spriteSys = client.System<SpriteSystem>();
            Assert.That(spriteSys.LayerMapTryGet((cGun, sprite), GunVisualLayers.Base, out var index, false));
            Assert.That(spriteSys.TryGetLayer((cGun, sprite), index, out var layer, false));
            Assert.That(layer!.Shader, Is.Null);
        });

        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Рисованный скин: слои оружия берутся из RSI скина без шейдера, после снятия — исходный RSI.
    /// Оружие без скина у той же обёртки красится шейдером.
    /// </summary>
    [Test]
    public async Task WrapSkinReplacesSprite()
    {
        const string wrapId = "AnCoStyleClassic";
        const string unskinnedGun = "NFWeaponSubMachineGunWt550";

        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Dirty = true });
        var server = pair.Server;
        var client = pair.Client;
        var map = await pair.CreateTestMap();
        var sWrap = server.System<WeaponWrapSystem>();

        EntityUid sGun = default;
        EntityUid sOther = default;
        await server.WaitPost(() =>
        {
            sGun = server.EntMan.SpawnEntity(Gun, map.GridCoords);
            sOther = server.EntMan.SpawnEntity(unskinnedGun, map.GridCoords);
        });
        await pair.RunTicksSync(5);

        string? originalPath = null;
        await client.WaitPost(() =>
        {
            var cGun = pair.ToClientUid(sGun);
            originalPath = client.EntMan.GetComponent<SpriteComponent>(cGun).BaseRSI?.Path.ToString();
        });

        await server.WaitPost(() =>
        {
            sWrap.SetWrap(sGun, wrapId);
            sWrap.SetWrap(sOther, wrapId);
        });
        await pair.RunTicksSync(5);

        await client.WaitAssertion(() =>
        {
            var spriteSys = client.System<SpriteSystem>();
            var cWrap = client.System<Content.Client._Horizon.WeaponWrap.WeaponWrapSystem>();
            var proto = client.ResolveDependency<IPrototypeManager>().Index<WeaponWrapPrototype>(wrapId);

            var cGun = pair.ToClientUid(sGun);
            var sprite = client.EntMan.GetComponent<SpriteComponent>(cGun);
            Assert.That(cWrap.TryGetSkin(cGun, proto, out var skin, out _), $"У {Gun} нет скина обёртки {wrapId}");
            foreach (var key in new[] { GunVisualLayers.Base, GunVisualLayers.Mag })
            {
                Assert.That(spriteSys.LayerMapTryGet((cGun, sprite), key, out var index, false));
                Assert.That(spriteSys.TryGetLayer((cGun, sprite), index, out var layer, false));
                Assert.That(layer!.ActualRsi, Is.EqualTo(skin), $"Слой {key} не взят из скина");
                Assert.That(layer.Shader, Is.Null, $"На слое {key} из скина не должно быть шейдера");
            }

            var cOther = pair.ToClientUid(sOther);
            var otherSprite = client.EntMan.GetComponent<SpriteComponent>(cOther);
            Assert.That(cWrap.TryGetSkin(cOther, proto, out _, out _), Is.False);
            Assert.That(spriteSys.LayerMapTryGet((cOther, otherSprite), GunVisualLayers.Base, out var otherIndex, false));
            Assert.That(spriteSys.TryGetLayer((cOther, otherSprite), otherIndex, out var otherLayer, false));
            Assert.That(otherLayer!.Shader, Is.Not.Null, "Оружие без скина должно краситься шейдером");
        });

        await server.WaitPost(() => sWrap.SetWrap(sGun, null));
        await pair.RunTicksSync(5);
        await client.WaitAssertion(() =>
        {
            var spriteSys = client.System<SpriteSystem>();
            var cGun = pair.ToClientUid(sGun);
            var sprite = client.EntMan.GetComponent<SpriteComponent>(cGun);
            Assert.That(spriteSys.LayerMapTryGet((cGun, sprite), GunVisualLayers.Base, out var index, false));
            Assert.That(spriteSys.TryGetLayer((cGun, sprite), index, out var layer, false));
            Assert.That(layer!.ActualRsi?.Path.ToString(), Is.EqualTo(originalPath));
            Assert.That(layer.Shader, Is.Null);
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RandomWrapIsPermanent()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Dirty = true });
        var server = pair.Server;
        var map = await pair.CreateTestMap();

        await server.WaitAssertion(() =>
        {
            var gun = server.EntMan.SpawnEntity(WrappedGun, map.GridCoords);
            var comp = server.EntMan.GetComponent<WeaponWrapComponent>(gun);
            Assert.That(comp.Wrap, Is.Not.Null);
            Assert.That(comp.Removable, Is.False);
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task WrapRollsReferenceValidWraps()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var protoMan = server.ResolveDependency<IPrototypeManager>();

        await server.WaitAssertion(() =>
        {
            foreach (var (proto, comp) in pair.GetPrototypesWithComponent<WeaponWrapItemComponent>())
            {
                Assert.That(protoMan.HasIndex(comp.Wrap), $"{proto.ID} ссылается на несуществующую обёртку {comp.Wrap}");
            }
        });

        await pair.CleanReturnAsync();
    }
}
