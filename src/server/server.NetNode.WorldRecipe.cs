using System.Globalization;
using System.Text.Json;
using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    // Per connection, never shared across a change of host. Main-thread natives
    // are not accessed by any receive/fast-path operation.
    private readonly object _nativeWorldRecipeGate=new();
    private readonly Dictionary<string,NativeWorldRecipe> _nativeWorldRecipes=new(StringComparer.Ordinal);
    private readonly Dictionary<string,long> _nativeWorldRecipeReplyAt=new(StringComparer.Ordinal);
    private readonly Dictionary<(string Map,long Graph),string> _nativeRecipeGraphHistory=new();
    private long _nextNativeWorldRecipeSerial;
    internal long NativeWorldRecipeHighWater=>Interlocked.Read(ref _nextNativeWorldRecipeSerial);
    internal long NextNativeWorldRecipeSerial()=>Interlocked.Increment(ref _nextNativeWorldRecipeSerial);

    // An identity-only token. A pending main-thread restart must not retain
    // its entire connection after the room closes.
    internal sealed class RestartAttempt(int seed,long floor)
    {
        internal int Seed {get;} = seed;
        internal long Floor {get;} = floor;
    }

    private readonly object restartGate=new();
    private volatile RestartAttempt? restart;
    internal bool OwnsRestart(RestartAttempt attempt)=>ReferenceEquals(restart,attempt);

    internal RestartAttempt? PrepareRestart(int seed,long floor)
    {
        if(IsHost || seed<=0 || floor<=0)return null;
        lock(restartGate)
        {
            if(!IsCurrentNetworkSession())return null;
            if(restart is {} active && floor<=active.Floor)
                return floor==active.Floor && seed==active.Seed ? active : null;
            var pending=new RestartAttempt(seed,floor);
            restart=pending;
            GameDataSync.ResetRestartPackets(this);
            return pending;
        }
    }

    internal NativeWorldRecipe? GetNativeWorldRecipe(string room,int run,string map,long after=0)
    {
        lock(_nativeWorldRecipeGate)
            return _nativeWorldRecipes.TryGetValue(map,out var r) && r.Matches(room,run,map,after)?r:null;
    }

    internal NativeWorldRecipe[] SnapshotNativeWorldRecipes(string room,int run)
    {
        lock(_nativeWorldRecipeGate)
            return _nativeWorldRecipes.Values.Where(r=>r.Room==room && r.Run==run).OrderBy(r=>r.Serial).ToArray();
    }

    internal void ClearNativeWorldRecipeCache()
    {
        lock(_nativeWorldRecipeGate)
        {
            _nativeWorldRecipes.Clear();
            _nativeWorldRecipeReplyAt.Clear();
            _nativeRecipeGraphHistory.Clear();
            Monitor.PulseAll(_nativeWorldRecipeGate);
        }
    }

    private bool CacheNativeWorldRecipe(NativeWorldRecipe r)
    {
        lock(_nativeWorldRecipeGate)
        {
            if(_nativeWorldRecipes.TryGetValue(r.Map,out var previous) && previous.Serial>=r.Serial)return false;
            if(_nativeWorldRecipes.Count>=24 && !_nativeWorldRecipes.ContainsKey(r.Map))
                _nativeWorldRecipes.Remove(_nativeWorldRecipes.MinBy(p=>p.Value.Serial).Key);
            _nativeWorldRecipes[r.Map]=r;
            Monitor.PulseAll(_nativeWorldRecipeGate);
            return true;
        }
    }

    internal void PublishNativeWorldRecipe(NativeWorldRecipe r)
    {
        if(!IsHost || !r.IsValid())return;
        var body=JsonSerializer.Serialize(r);
        if(body.Length>NativeWorldRecipe.MaxWireChars || !CacheNativeWorldRecipe(r))return;
        if(HasAnyConnection())SendRaw("WRECIPE|"+body);
    }

    private void ReceiveNativeWorldRecipe(string body)
    {
        if(_role!=NetRole.Client || !IsCurrentNetworkSession())return;
        if(NativeWorldRecipe.Parse(body) is {} recipe && CacheNativeWorldRecipe(recipe) && recipe.Map=="PrisonStart")
            GameDataSync.NotifyCellMaterial(this);
    }

    internal void RequestNativeWorldRecipe(string map)
    {
        if(_role==NetRole.Client && HasAnyConnection() && NativeWorldRecipe.Name(map,64))
            SendRaw("WRECIPEREQ|"+map);
    }

    private void ResendNativeWorldRecipe(string map)
    {
        if(!IsHost || !NativeWorldRecipe.Name(map,64))return;
        NativeWorldRecipe? r;
        lock(_nativeWorldRecipeGate)
        {
            if(!_nativeWorldRecipes.TryGetValue(map,out r))return;
            var now=Environment.TickCount64;
            if(_nativeWorldRecipeReplyAt.TryGetValue(map,out var next) && now<next)return;
            if(_nativeWorldRecipeReplyAt.Count>=24 && !_nativeWorldRecipeReplyAt.ContainsKey(map))
                _nativeWorldRecipeReplyAt.Clear();
            _nativeWorldRecipeReplyAt[map]=now+550;
        }
        SendRaw("WRECIPE|"+JsonSerializer.Serialize(r));
        SendRecipeGraph(r.Map,r.Graph);
        foreach(var side in r.Sides??[])SendRecipeGraph(side.Map,side.Graph);
    }

    private void SendRecipeGraph(string map,long graph)
    {
        string? json;
        lock(_nativeWorldRecipeGate)_nativeRecipeGraphHistory.TryGetValue((map,graph),out json);
        if(json!=null)SendRaw("LGRAPH|"+json);
        else ResendCachedLevelGraph(map);
    }

    internal bool TryGetNativeRecipeGraphJson(string map,long graph,out string? json)
    {
        lock(_nativeWorldRecipeGate)
            return _nativeRecipeGraphHistory.TryGetValue((map,graph),out json) && !string.IsNullOrEmpty(json);
    }

    internal bool RegisterRestoredRecipeGraph(string map,string json,out long graph,out string graphDigest)
    {
        graph=0;
        graphDigest="";
        if(string.IsNullOrEmpty(map) || string.IsNullOrEmpty(json))return false;
        try
        {
            using var doc=JsonDocument.Parse(json);
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object ||
               !root.TryGetProperty("LevelId",out var id) || id.ValueKind!=JsonValueKind.String ||
               !id.ValueEquals(map) || !root.TryGetProperty("Seq",out var expected) ||
               expected.ValueKind!=JsonValueKind.Number || !expected.TryGetInt64(out long seq) || seq<=0)
                return false;
            lock(_nativeWorldRecipeGate)
            {
                if(_nativeRecipeGraphHistory.TryGetValue((map,seq),out var known))
                {
                    if(!string.Equals(json,known,StringComparison.Ordinal))return false;
                }
                else
                {
                    if(_nativeRecipeGraphHistory.Count>=30)
                        _nativeRecipeGraphHistory.Remove(_nativeRecipeGraphHistory.Keys.MinBy(k=>k.Graph));
                    _nativeRecipeGraphHistory[(map,seq)]=json;
                }
            }
            graph=seq;
            graphDigest=NativeWorldRecipe.Digest(json);
            return true;
        }
        catch(JsonException){return false;}
    }

    internal bool TryGetNativeWorldRecipeMaterial(string map,out long graph,out string graphDigest,out double preGraphRand)
    {
        graph=0;
        graphDigest="";
        preGraphRand=0;
        string? seed,json;
        lock(_hostCacheSync)
        {
            _cachedHostLevelSeedsByLevelId.TryGetValue(map,out seed);
            _cachedHostLevelGraphsByLevelId.TryGetValue(map,out json);
        }
        if(string.IsNullOrEmpty(seed) || string.IsNullOrEmpty(json))return false;
        var idx=seed.LastIndexOf('|');
        if(idx<0 || !double.TryParse(seed.AsSpan(idx+1),NumberStyles.Float,CultureInfo.InvariantCulture,out preGraphRand) ||
            !double.IsFinite(preGraphRand)) return false;
        return RegisterRestoredRecipeGraph(map,json,out graph,out graphDigest);
    }
}
