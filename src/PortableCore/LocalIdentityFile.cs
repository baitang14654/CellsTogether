namespace DeadCellsMultiplayerMod;

// Two processes sharing Play/Profile can reach the main menu together.
// Publish a complete JSON file with a single rename. Only one first-run
// identity wins and every reader sees either the old or the new document.
internal static class LocalIdentityFile
{
    internal static string LoadOrCreate(string path,Func<string> initial)
    {
        if(!File.Exists(path))Publish(path,initial(),false);
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        using var text=new StreamReader(file);
        return text.ReadToEnd();
    }

    internal static void Publish(string path,string json,bool replace=true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temp,json);
            try { File.Move(temp,path,replace); }
            catch(IOException) when(!replace && File.Exists(path)) { }
        }
        finally
        {
            if(File.Exists(temp))File.Delete(temp);
        }
    }
}
