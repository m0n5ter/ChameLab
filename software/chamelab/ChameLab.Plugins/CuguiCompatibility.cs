using System.Text.Json;
using Lua;

namespace ChameLab.Plugins;

internal static class CuguiCompatibility
{
    public static async Task InstallAsync(LuaState state, PluginPackage package, Action checkCall, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(package.ReadSource("cugui-resources.json"));
        var resources = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        var loaded = new Dictionary<string, LuaValue>(StringComparer.Ordinal);
        var loading = new HashSet<string>(StringComparer.Ordinal);
        var resourcesApi = new LuaTable
        {
            ["get"] = new LuaFunction((context, _) =>
            {
                checkCall();
                var key = context.GetArgument<string>(0);
                return new(context.Return(resources.TryGetValue(key, out var value) ? value : throw new KeyNotFoundException("Unknown plugin resource: " + key)));
            }),
        };
        resourcesApi["require"] = new LuaFunction(async (context, token) =>
        {
            checkCall();
            var key = context.GetArgument<string>(0);
            if (loaded.TryGetValue(key, out var cached)) return context.Return(cached);
            if (!resources.TryGetValue(key, out var code)) throw new KeyNotFoundException("Unknown plugin resource: " + key);
            if (!loading.Add(key)) throw new FormatException("Circular plugin resource dependency: " + key);
            try
            {
                var values = await context.State.DoStringAsync(code, key, token).ConfigureAwait(false);
                var value = values.Length == 0 || values[0].Type == LuaValueType.Nil ? (LuaValue)true : values[0];
                loaded.Add(key, value);
                return context.Return(value);
            }
            finally { loading.Remove(key); }
        });
        state.Environment["__cugui_resources"] = resourcesApi;
        await state.DoStringAsync(Bootstrap, "CUGUI compatibility", ct).ConfigureAwait(false);
        state.Environment["__cugui_resources"] = LuaValue.Nil;
    }

    private const string Bootstrap = """
        local native = chamelab
        local resources = __cugui_resources
        local function checked(name, methods)
            return setmetatable(methods, {__index=function(_,key) error('Unsupported CUGUI API: '..name..'.'..tostring(key)) end})
        end
        local ui = {}
        function ui.info(message) native.ui.message('', tostring(message)) end
        ui.warning = ui.info
        ui.error = ui.info
        ui.snackbar = native.log
        function ui.input(message, options)
            options = options or {}
            local kind = options.type or 'text'
            if options.secret then error('Secret CUGUI input is not available in this host.') end
            if kind == 'choice' or kind == 'boolean' then
                local choices = {}
                if kind == 'boolean' then
                    choices = {{id='true',label='Yes'},{id='false',label='No'}}
                else
                    for _, value in ipairs(options.choices or {}) do
                        choices[#choices+1] = {id=value,label=value}
                    end
                end
                local value = native.ui.choose('',message,choices,{
                    presentation=options.presentation or 'dropdown',
                    default=options.default ~= nil and tostring(options.default) or ''
                })
                if value == nil then return nil end
                if kind == 'boolean' then return value == 'true' end
                return value
            end
            if kind ~= 'text' and kind ~= 'number' then error('Unsupported CUGUI input type: '..kind) end
            while true do
                local value = native.ui.input('',message,options.default ~= nil and tostring(options.default) or '')
                if value == nil then return nil end
                if kind == 'number' then
                    local number = tonumber(value)
                    if number ~= nil and number == number and number ~= math.huge and number ~= -math.huge then return number end
                elseif not options.required or #value > 0 then return value end
                ui.warning('Enter a valid '..kind..' value.')
            end
        end
        local themes = {system='Default',light='Light',dark='Dark'}
        local settings = {}
        function settings.get()
            local theme = native.settings.get('theme')
            return {theme=theme == 'Default' and 'system' or string.lower(theme), language=native.settings.get('language')}
        end
        function settings.options()
            local languages = {}
            for _, language in ipairs(native.settings.languages()) do
                if language.code ~= '' then languages[#languages+1] = language.code end
            end
            return {language=languages,theme={'system','light','dark'}}
        end
        function settings.update(patch)
            local languages = {}
            for _, language in ipairs(native.settings.languages()) do languages[language.code] = true end
            for key,value in pairs(patch) do
                assert(key == 'theme' or key == 'language','Unsupported CUGUI setting: '..tostring(key))
                if key == 'theme' then assert(themes[value],'Unknown theme')
                else assert(languages[value],'Unknown language') end
            end
            for key,value in pairs(patch) do native.settings.set(key,key == 'theme' and themes[value] or value) end
            return settings.get()
        end
        local function dictionary_from_native(dictionary)
            if dictionary == nil then return nil end
            local keys = {}
            for _, key in ipairs(dictionary.keys) do keys[#keys+1] = native.bytes.from_hex(key) end
            dictionary.keys = keys
            dictionary.keyLength = #keys > 0 and #keys[1]*2 or 12
            return dictionary
        end
        local dictionaries = {}
        function dictionaries.decode(text,name) return dictionary_from_native(native.dictionaries.decode(text,name or 'Imported dictionary')) end
        function dictionaries.get(id) return dictionary_from_native(native.dictionaries.get(id)) end
        function dictionaries.list()
            local list = {}
            for _, summary in ipairs(native.dictionaries.list()) do list[#list+1] = dictionaries.get(summary.id) end
            return list
        end
        function dictionaries.save(dictionary)
            local keys = {}
            for _, key in ipairs(dictionary.keys or {}) do
                keys[#keys+1] = type(key) == 'string' and key or native.bytes.to_hex(key)
            end
            return native.dictionaries.save({name=dictionary.name,keys=keys})
        end
        function dictionaries.encode(dictionary)
            local keys = {}
            for _, key in ipairs(dictionary.keys or {}) do keys[#keys+1] = native.bytes.to_hex(key) end
            return table.concat(keys,'\n')
        end
        local recovery = {}
        function recovery.nested(capture)
            local keys = native.recovery.nested({uid=capture.uid,distance=capture.distance,
                nt0=capture.nt0,nt0_enc=capture.nt0Enc,par0=capture.par0,
                nt1=capture.nt1,nt1_enc=capture.nt1Enc,par1=capture.par1})
            local values = {}
            for _, key in ipairs(keys) do values[#values+1] = tonumber(key,16) end
            return values
        end
        chameleon = checked('chameleon',{
            ui=checked('ui',ui),settings=checked('settings',settings),resources=checked('resources',resources),
            cards=checked('cards',{list=native.library.cards}),
            dictionaries=checked('dictionaries',dictionaries),recovery=checked('recovery',recovery)
        })
        require = resources.require
        """;
}
