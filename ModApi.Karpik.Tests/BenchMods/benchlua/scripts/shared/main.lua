ecs.system('Damage', {
    phase = 'FixedUpdate',
    queries = { targets = { write = { ecs.getComponent('game:Health') } } },
    execute = function(ctx)
        for _, hp in ctx:query('targets') do
            hp.current = hp.current - 8 * ctx.dt
        end
    end
})
