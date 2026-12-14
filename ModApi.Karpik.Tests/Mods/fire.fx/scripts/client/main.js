const Ignited = ecs.getEvent('fire:Ignited');
const Burning = ecs.getComponent('fire:Burning');
const Stats = ecs.getComponent('game:Stats');
const Health = ecs.getComponent('game:Health');
const state = mod.state({ frames: 0 });

const Links = ecs.getComponent('fire:Links');
ecs.system('Copy', {
    phase: 'Presentation', queries: { links: { write: [Links] } },
    execute(ctx) {
        for (const [e, links] of ctx.query('links')) {
            const saved = ecs.copy(links);
            saved.damage.critical = false;
            if (!links.damage.critical || saved.damage.serial !== 9007199254740993n) throw Error('Invalid snapshot');
            links.target = saved.target;
            links.icon = saved.icon;
            if (links.damage.serial !== 9007199254740993n) throw Error('Inexact value');
            links.damage.serial = -9223372036854775808n;
        }
    }
});

const spark = assets.ref('fire.media:fx/spark');
const sound = assets.ref('fire.media:audio/ignite');
let saved;
ecs.system('BadAsset', {phase: 'Presentation', services: ['audio'],
    execute(ctx) { ctx.services.audio.play(spark, 1, 1); }});
ecs.system('Fraction', {phase: 'Presentation', services: ['audio'],
    execute(ctx) { ctx.services.audio.play(sound, 1.5, 1); }});
ecs.system('ExpiredService', {phase: 'Presentation', execute() { saved(sound, 1, 1); }});
ecs.system('Show', {
    phase: 'Presentation', events: [Ignited], services: ['audio', 'particles'],
    queries: { stats: {write: [Stats]}, active: {read: [Burning, Health]} },
    execute(ctx) {
        if (ctx.services.audio.shutdown !== undefined) throw Error('Private method exposed');
        saved = ctx.services.audio.play;
        let count = 0, sum = 0, alive = 0;
        for (const ev of ctx.events(Ignited)) {
            if (ev.damage.kind !== 1 || ev.damage.critical !== true || ev.damage.serial !== 9007199254740993n ||
                ev.mask !== 18446744073709551615n) throw Error('Event conversion failed');
            ctx.services.particles.spawn(spark, ev.x, ev.y);
            ctx.services.audio.play(sound, ev.x, ev.y);
            count++;
            sum += ev.x;
        }
        for (const [e, fire, hp] of ctx.query('active')) {
            if (fire.seconds > 0 && hp.current > 0) alive++;
        }
        for (const [e, stats] of ctx.query('stats')) {
            stats.count += count;
            stats.sum += sum;
            stats.active = alive;
            stats.frames = ++state.frames;
        }
    }
});
