using System.Runtime.CompilerServices;
using ChameLab.Sqlite;

namespace ChameLab.Cli.Tests;

internal static class SqliteInit
{
    [ModuleInitializer]
    internal static void Initialize() => NativeSqliteRegistration.Register();
}
