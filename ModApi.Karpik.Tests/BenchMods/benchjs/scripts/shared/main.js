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

const pair = { targets: { read: ['game:BurnRate'], write: ['game:Health'] } };
ecs.system('Pair', {
    phase: 'FixedUpdate', queries: pair,
    execute(ctx) {
        const dt = ctx.dt;
        for (const [, fire, hp] of ctx.query('targets')) hp.current -= fire.rate * dt;
    }
});

ecs.system('Blocks', {
    phase: 'FixedUpdate', queries: pair,
    execute(ctx) {
        const dt = ctx.dt;
        for (const [fire, hp] of ctx.batch('targets')) {
            const rate = fire.rate, current = hp.current;
            for (let i = 0; i < current.length; i++) current[i] -= rate[i] * dt;
        }
    }
});

ecs.system('InvalidBlock', {
    phase: 'FixedUpdate', queries: pair,
    execute(ctx) {
        for (const [, hp] of ctx.batch('targets')) {
            hp.current[0] = 0;
            hp.current[1] = NaN;
        }
    }
});

ecs.system('Detached', {
    phase: 'FixedUpdate', queries: pair,
    execute(ctx) {
        let previous;
        for (const [, hp] of ctx.batch('targets')) {
            if (previous) previous[0] = NaN;
            previous = hp.current;
        }
        previous[0] = NaN;
    }
});

ecs.system('AbortBlock', {
    phase: 'FixedUpdate', queries: pair,
    execute(ctx) {
        for (const [, hp] of ctx.batch('targets')) {
            hp.current[0] = 0;
            throw Error('Abort block');
        }
    }
});

ecs.system('EarlyBlock', {
    phase: 'FixedUpdate', queries: pair,
    execute(ctx) {
        for (const [, hp] of ctx.batch('targets')) {
            hp.current[0] = -1;
            return;
        }
    }
});
