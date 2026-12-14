ecs.system('Damage', {
    phase = 'FixedUpdate',
    queries = { targets = { write = { ecs.getComponent('game:Health') } } },
    execute = function(ctx)
        for _, hp in ctx:query('targets') do
            hp.current = hp.current - 8 * ctx.dt
        end
    end
})

ecs.system('Consume', {
    phase = 'FixedUpdate',
    queries = { targets = { write = { 'game:Fuel' } } },
    execute = function(ctx)
        for _, fuel in ctx:query('targets') do
            fuel.value = fuel.value - 1
        end
    end
})

local pair = { targets = { read = { 'game:BurnRate' }, write = { 'game:Health' } } }
ecs.system('Pair', {
    phase = 'FixedUpdate', queries = pair,
    execute = function(ctx)
        local dt = ctx.dt
        for _, fire, hp in ctx:query('targets') do hp.current = hp.current - fire.rate * dt end
    end
})

ecs.system('Blocks', {
    phase = 'FixedUpdate', queries = pair,
    execute = function(ctx)
        local dt = ctx.dt
        for fire, hp in ctx:batch('targets') do
            local rate, current = fire.rate, hp.current
            for i = 1, #current do current[i] = current[i] - rate[i] * dt end
        end
    end
})

ecs.system('ReadonlyBlock', {
    phase = 'FixedUpdate', queries = pair,
    execute = function(ctx)
        for fire, hp in ctx:batch('targets') do
            hp.current[1] = 0
            fire.rate[1] = 0
            break
        end
    end
})
