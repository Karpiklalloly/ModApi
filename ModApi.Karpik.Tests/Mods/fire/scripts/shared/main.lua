local Health = ecs.getComponent('game:Health')
local Burning = ecs.component('Burning', { seconds = types.f32 })

local Cell = ecs.getComponent('game:Cell')
local Fuel = ecs.getComponent('game:Fuel')
local Kind = types.enum('Kind', types.u8, { Fire = 1, Ice = 2 })
local Damage = types.struct('Damage', { kind = Kind, critical = types.bool, serial = types.i64 })
local Ignited = ecs.event('Ignited', { x = types.i32, y = types.i32, damage = Damage, mask = types.u64 })
local Links = ecs.component('Links', { target = types.entity, icon = types.asset, damage = Damage })

ecs.system('Copy', {
    phase = 'FixedUpdate', queries = { links = { write = { Links } } },
    execute = function(ctx)
        for e, links in ctx:query('links') do
            links.target = links.target
            links.icon = links.icon
            links.damage.kind = Kind.Fire
            links.damage.critical = true
            links.damage.serial = types.int64('9007199254740993')
            local saved = ecs.copy(links)
            saved.damage.critical = false
            links.damage.serial = saved.damage.serial
            links.target = saved.target
            links.icon = saved.icon
        end
    end
})

ecs.system('Spread', {
    phase = 'FixedUpdate',
    queries = {
        fires = { read = { Cell, Burning } },
        targets = { read = { Cell, Health }, with = { Fuel }, without = { Burning } }
    },
    structural = { Burning }, emit = { Ignited },
    execute = function(ctx)
        local hot = {}
        for e, cell, fire in ctx:query('fires') do
            hot[cell.x] = hot[cell.x] or {}
            hot[cell.x][cell.y] = true
        end
        local function lit(x, y) return hot[x] and hot[x][y] end
        for e, cell, hp in ctx:query('targets') do
            local x, y = cell.x, cell.y
            if hp.current > 0 and (lit(x-1,y) or lit(x+1,y) or lit(x,y-1) or lit(x,y+1)) then
                ctx.commands:add(e, Burning, { seconds = 3 })
                ctx.commands:emit(Ignited, { x = cell.x, y = cell.y, mask = types.uint64('18446744073709551615'),
                    damage = { kind = Kind.Fire, critical = true, serial = types.int64('9007199254740993') } })
            end
        end
    end
})

ecs.system('Burn', {
    phase = 'FixedUpdate',
    queries = { fires = { write = { Health, Burning } } },
    structural = { Burning },
    execute = function(ctx)
        for e, hp, fire in ctx:query('fires') do
            hp.current = math.max(0, hp.current - 8 * math.min(ctx.dt, fire.seconds))
            fire.seconds = math.max(0, fire.seconds - ctx.dt)
            if fire.seconds == 0 then ctx.commands:remove(e, Burning) end
        end
    end
})

ecs.system('Readonly', {
    phase = 'FixedUpdate', queries = { targets = { read = { Health } } },
    execute = function(ctx)
        for e, hp in ctx:query('targets') do hp.current = 100 end
    end
})

ecs.system('Expired', {
    phase = 'FixedUpdate', queries = { targets = { write = { Health } } },
    execute = function(ctx)
        local saved
        for e, hp in ctx:query('targets') do
            if saved then saved.current = 100 end
            saved = hp
        end
    end
})
