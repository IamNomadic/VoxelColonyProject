using System;
using System.Collections.Generic;

[Serializable]
public class PatchEntry
{
    public string patchNumber;
    public string date;
    public List<string> changes = new List<string>();

    public PatchEntry(string version)
    {
        patchNumber = version;
        date = DateTime.Now.ToString("MMMM dd, yyyy");
    }
}
