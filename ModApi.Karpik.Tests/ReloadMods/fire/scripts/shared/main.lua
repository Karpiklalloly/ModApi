local state = mod.state({ ticks = 0 })
local kind = types.enum('Kind', types.u8, { Fire = 1 })
local burning = ecs.component('Burning', { kind = kind, seconds = types.f32 })
local hp = ecs.getComponent('game:Health')
local stats = ecs.getComponent('game:Stats')
ecs.system('Burn', {
    phase = 'FixedUpdate', queries = { targets = { write = { hp, burning, stats } } },
    execute = function(ctx)
        state.ticks = state.ticks + 1
        for e, h, fire, s in ctx:query('targets') do
            h.current = h.current - 8 * ctx.dt
            fire.seconds = fire.seconds - ctx.dt
            s.count = state.ticks
        end
    end
})
