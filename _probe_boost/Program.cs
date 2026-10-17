using System;
using System.Linq;
using CtsStudio.Core;

class P {
    static void Main(string[] a) {
        var info = SaveModel.Load(a[0]);
        Console.WriteLine("parseError=" + (info.parseError ?? "(null)"));
        Console.WriteLine("items=" + info.items.Count);
        Console.WriteLine("--- stateVars ad/pass/noads/boost/nano ---");
        foreach (var i in info.items.Where(x => x.group == "stateVars")) {
            string k = (i.id ?? string.Empty).ToLowerInvariant();
            if (k.Contains("ad") || k.Contains("pass") || k.Contains("noad") || k.Contains("boost") || k.Contains("nano"))
                Console.WriteLine("  " + i.group + "/" + i.id + "  owned=" + i.owned + " exp=" + i.ownedExponent);
        }
        Console.WriteLine("--- custom ad/pass/noads/boost ---");
        foreach (var c in info.custom) {
            string k = (c.key ?? string.Empty).ToLowerInvariant();
            if (k.Contains("ad") || k.Contains("pass") || k.Contains("noad") || k.Contains("boost"))
                Console.WriteLine("  " + c.key + " = " + c.value);
        }
    }
}