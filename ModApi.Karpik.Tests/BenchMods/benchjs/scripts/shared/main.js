ecs.system('Damage', {
    phase: 'FixedUpdate',
    queries: { targets: { write: [ecs.getComponent('game:Health')] } },
    execute(ctx) {
        for (const [, hp] of ctx.query('targets')) {
            hp.current = hp.current - 8 * ctx.dt;
        }
    }
});
