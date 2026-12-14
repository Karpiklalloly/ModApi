ecs.system('Damage', {
    phase: 'FixedUpdate',
    queries: { targets: { write: [ecs.getComponent('game:Health')] } },
    execute(ctx) {
        for (const [, hp] of ctx.query('targets')) {
            hp.current = hp.current - 8 * ctx.dt;
        }
    }
});

ecs.system('Expired', {
    phase: 'FixedUpdate',
    queries: { targets: { write: ['game:Health'] } },
    execute(ctx) {
        let saved;
        for (const [, hp] of ctx.query('targets')) {
            if (saved) saved.current = 0;
            saved = hp;
        }
    }
});

ecs.system('Readonly', {
    phase: 'FixedUpdate',
    queries: { targets: { read: ['game:Health'] } },
    execute(ctx) { for (const [, hp] of ctx.query('targets')) hp.current = 1; }
});

ecs.system('Break', {
    phase: 'FixedUpdate',
    queries: { targets: { write: ['game:Health'] } },
    execute(ctx) {
        let saved;
        for (const [, hp] of ctx.query('targets')) { saved = hp; break; }
        saved.current = 0;
    }
});

ecs.system('InvalidNumber', {
    phase: 'FixedUpdate',
    queries: { targets: { write: ['game:Health'] } },
    execute(ctx) { for (const [, hp] of ctx.query('targets')) hp.current = NaN; }
});

ecs.system('Variable', {
    phase: 'FixedUpdate',
    queries: { targets: { write: ['game:Health'] } },
    execute(ctx) {
        for (const [, hp] of ctx.query('targets')) {
            const value = hp.current;
            hp.current = value - (value % 2 ? 16 : 8) * ctx.dt;
        }
    }
});

ecs.system('Pair', {
    phase: 'FixedUpdate', queries: { targets: { read: ['game:BurnRate'], write: ['game:Health'] } },
    execute(ctx) {
        const dt = ctx.dt;
        for (const [, fire, hp] of ctx.query('targets')) hp.current -= fire.rate * dt;
    }
});
