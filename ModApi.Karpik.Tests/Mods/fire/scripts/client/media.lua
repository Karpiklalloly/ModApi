local spark = assets.ref('fire.media:fx/spark')
local sound = assets.ref('fire.media:audio/ignite')
local ignited = ecs.getEvent('fire:Ignited')
local saved
ecs.system('Show', {
    phase = 'Presentation', services = { 'audio', 'particles' }, events = { ignited },
    execute = function(ctx)
        local audio = ctx.services.audio
        if audio.shutdown then audio:shutdown() end
        for ev in ctx:events(ignited) do
            ctx.services.particles:spawn(spark, ev.x, ev.y)
            audio:play(sound, ev.x, ev.y)
        end
        saved = function() audio:play(sound, 1, 1) end
    end
})
ecs.system('BadAsset', { phase = 'Presentation', services = { 'audio' },
    execute = function(ctx) ctx.services.audio:play(spark, 1, 1) end })
ecs.system('ExpiredService', { phase = 'Presentation', execute = function() saved() end })
