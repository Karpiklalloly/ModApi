const state = mod.state({ ticks: 0 });
let temporary = 0;
ecs.system('Observe', {
    phase: 'FixedUpdate', after: ['fire:Burn'],
    queries: { targets: { write: [ecs.getComponent('game:Stats')] } },
    execute(ctx) {
        for (const [e, s] of ctx.query('targets')) {
            s.frames = ++state.ticks;
            s.sum = ++temporary;
            if (s.count !== s.frames) throw Error('Execution order or state mismatch');
        }
    }
});
