using MiniNinjas.Launcher;
var (list, path, note) = Achievements.Read();
Console.WriteLine($"save: {path}");
if (note != null) Console.WriteLine($"note: {note}");
var real = list.Where(a => a.Enum != "ePLATINUM").ToList();
Console.WriteLine($"earned {real.Count(a => a.Earned)} / {real.Count}\n");
// the exact table Api.open_achievement_icons() writes into achievements/names.txt
Console.WriteLine("  #   file name              tier      title");
Console.WriteLine("  --  ---------------------  --------  -----------------------------");
foreach (var a in list)
    Console.WriteLine($"  {a.Index:00}  {a.Enum,-21}  {a.Tier,-8}  {a.Title}");
