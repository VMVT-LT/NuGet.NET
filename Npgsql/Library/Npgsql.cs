using Npgsql;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Vmvt.Npgsql;

/// <summary>Duomenų bazės pagalbininkas</summary>
/// <remarks>Inicijuoti naują prisijungimą</remarks>
public class DB {
	/// <summary>Standartinis DB prisijungimas</summary>
	public static DB Default { get; set; } = new("User ID=postgres; Password=postgres; Server=localhost:5432; Database=postgres;");

	/// <summary>Duomenų bazės prisijungimas</summary>
	public NpgsqlDataSource Source { get; }

	/// <summary>Užklausos nutraukimo laikas</summary>
	public int Timeout { get; set; } = 30;

	/// <summary>Įrašų skaičiaus atnaujinimas (sekundės)</summary>
	public int CountReset { get; set; } = 5000;

	/// <summary>Print query to console</summary>
	public bool Debug { get; set; }
	/// <summary>Print query numbering</summary>
	public long DebugIncr { get; set; }

	/// <summary></summary><param name="connStr"></param>
	public DB(string connStr) {
		Source = new NpgsqlDataSourceBuilder(connStr).EnableDynamicJson().ConfigureJsonOptions(DBConfig.JsonOpts).Build();
	}

	/// <summary></summary><param name="connStr"></param><param name="build"></param>
	public DB(string connStr, Action<NpgsqlDataSourceBuilder> build) {
		var bld = new NpgsqlDataSourceBuilder(connStr).EnableDynamicJson().ConfigureJsonOptions(DBConfig.JsonOpts);
		build(bld); Source = bld.Build();
	}


	/// <summary>Didžiausias įsimenamų įrašų skaičių kiekis (užklausų variantų)</summary>
	public int CountCacheSize { get; set; } = 5000;

	private readonly ConcurrentDictionary<string, (int num, DateTime tmo)> Counts = [];
	private DateTime CountClean { get; set; } = DateTime.UtcNow.AddMinutes(5);

	/// <summary>Įrašų skaičiaus raktas: SHA-256 maiša, kad podėlis nelaikytų paieškos frazių (vienas įrašas užima tiek pat atminties nepriklausomai nuo frazės ilgio)</summary>
	private static string CountKey(string table, string? where, Dictionary<string, object?>? param) {
		using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		HashAdd(h, table); HashAdd(h, where);
		if (param is not null) foreach (var i in param) {
			HashAdd(h, i.Key);
			if (i.Value is IEnumerable lst and not string) { foreach (var j in lst) HashAdd(h, j?.ToString()); HashAdd(h, null, -2); }
			else HashAdd(h, i.Value?.ToString());
		}
		return Convert.ToHexString(h.GetHashAndReset());
	}

	/// <summary>Reikšmė su ilgio prefiksu, kad skirtingos parametrų reikšmės ("ab"+"c" ir "a"+"bc") nesutaptų</summary>
	private static void HashAdd(IncrementalHash h, string? val, int nul = -1) {
		Span<byte> len = stackalloc byte[4];
		BinaryPrimitives.WriteInt32LittleEndian(len, val?.Length ?? nul);
		h.AppendData(len);
		if (val is not null) h.AppendData(MemoryMarshal.AsBytes(val.AsSpan()));
	}

	/// <summary>Užklausos įrašų skaičiaus gavimas</summary>
	/// <param name="table">Lentelė</param>
	/// <param name="where">WHERE sąlyga</param>
	/// <param name="param">Užklausos parametrai</param>
	/// <returns>Įrašų skaičius</returns>
	public async Task<int> GetCount(string table, string? where, Dictionary<string, object?>? param = null) {
		var qry = CountKey(table, where, param);
		var now = DateTime.UtcNow;
		if (Counts.TryGetValue(qry, out var cnt) && cnt.tmo > now) return cnt.num;

		if (Counts.Count >= CountCacheSize) { Counts.Clear(); }
		else if (CountClean < now) {
			CountClean = now.AddSeconds(CountReset * 2);
			foreach (var i in Counts) {
				if (i.Value.tmo < now) Counts.TryRemove(i.Key, out _);
			}
		}

		using var db = new DBRead($"SELECT count(*) FROM {table}{where};", param, this) { Timeout = Timeout };
		await using var rdr = await db.GetReader();
		if (await rdr.ReadAsync()) return (Counts[qry] = (rdr.GetInt32(0), DateTime.UtcNow.AddSeconds(CountReset))).num;
		return 0;
	}

	/// <summary>Paleisti duomenų bazės užklausą</summary>
	/// <param name="sql">Užklausos tekstas</param>
	/// <param name="param">Parametrai</param>
	/// <returns>Paveiktų įrašų skaičius</returns>
	public async Task<int> Execute(string sql, params (string key, object? val)[] param) {
		using var rdr = new DBRead(sql, this, param) { Timeout = Timeout }; return await rdr.Execute();
	}

	/// <summary>Paleisti duomenų bazės užklausą</summary>
	/// <param name="sql">Užklausos tekstas</param>
	/// <param name="key">Parametras</param>
	/// <param name="val">Parametro reikšmė</param>
	/// <returns>Paveiktų įrašų skaičius</returns>
	public async Task<int> Execute(string sql, string key, object? val) {
		using var rdr = new DBRead(sql, key, val, this) { Timeout = Timeout }; return await rdr.Execute();
	}

	/// <summary>Gauti pirmo įrašo pirmo lauko reikšmę</summary>
	/// <typeparam name="T">Reikšmės tipas</typeparam>
	/// <param name="sql">Užklausos tekstas</param>
	/// <param name="param">Parametrai</param>
	/// <returns>Reikšmė arba default, jei įrašo nėra ar reikšmė NULL</returns>
	public async Task<T?> ExecuteScalar<T>(string sql, params (string key, object? val)[] param) {
		using var rdr = new DBRead(sql, this, param) { Timeout = Timeout }; return await rdr.GetScalar<T>();
	}

	/// <summary>Gauti pirmo įrašo pirmo lauko reikšmę</summary>
	/// <typeparam name="T">Reikšmės tipas</typeparam>
	/// <param name="sql">Užklausos tekstas</param>
	/// <param name="key">Parametras</param>
	/// <param name="val">Parametro reikšmė</param>
	/// <returns>Reikšmė arba default, jei įrašo nėra ar reikšmė NULL</returns>
	public async Task<T?> ExecuteScalar<T>(string sql, string key, object? val) {
		using var rdr = new DBRead(sql, key, val, this) { Timeout = Timeout }; return await rdr.GetScalar<T>();
	}


	/// <summary>Inicijuoti duomenų skaitytuvą</summary>
	/// <param name="sql">Užklausos tekstas</param>
	public DBRead Read(string sql) => new(sql, this) { Timeout = Timeout };

	/// <summary>Inicijuoti duomenų skaitytuvą</summary>
	/// <param name="sql">Užklausos tekstas</param><param name="param">parametrų rinkinys</param>
	public DBRead Read(string sql, Dictionary<string, object?>? param) => new(sql, param, this) { Timeout = Timeout };

	/// <summary>Inicijuoti duomenų skaitytuvą</summary>
	/// <param name="sql">Užklausos tekstas</param><param name="param">parametrų rinkinys</param>
	public DBRead Read(string sql, params (string key, object? val)[] param) => new(sql, this, param) { Timeout = Timeout };

	/// <summary>Inicijuoti duomenų skaitytuvą</summary>
	/// <param name="sql">Užklausos tekstas</param><param name="key">Parametro pavadinimas</param><param name="value">Parametro reikšmė</param>
	public DBRead Read(string sql, string key, object? value) => new(sql, key, value, this) { Timeout = Timeout };



	/// <summary>Duomenų įkėlimo konstruktorius</summary>
	/// <param name="table">Lentelės pavadinimas</param><param name="fld">Įkeliami laukai</param>
	public DBImport Import(string table, List<string> fld) => new(table, fld, Source);

	/// <summary>Duomenų puslapiavimo užklausa</summary>
	/// <typeparam name="T"></typeparam><param name="sql"></param>
	public DBPaging<T> Paging<T>(string sql) where T : new() => new(sql, this);

	/// <summary>Paleisti duomenų bazės užklausą</summary>
	/// <param name="sql">Užklausos tekstas</param><param name="param">Parametrai</param><returns>Paveiktų įrašų skaičius</returns>
	public static async Task<int> Exec(string sql, params (string key, object? val)[] param) => await Default.Execute(sql, param);

	/// <summary>Paleisti duomenų bazės užklausą</summary>
	/// <param name="sql">Užklausos tekstas</param><param name="key">Parametras</param><param name="val">Parametro reikšmė</param><returns>Paveiktų įrašų skaičius</returns>
	public static async Task<int> Exec(string sql, string key, object? val) => await Default.Execute(sql, key, val);

	/// <summary>Gauti pirmo įrašo pirmo lauko reikšmę</summary>
	/// <typeparam name="T">Reikšmės tipas</typeparam><param name="sql">Užklausos tekstas</param><param name="param">Parametrai</param><returns>Reikšmė arba default, jei įrašo nėra ar reikšmė NULL</returns>
	public static async Task<T?> ExecScalar<T>(string sql, params (string key, object? val)[] param) => await Default.ExecuteScalar<T>(sql, param);

	/// <summary>Gauti pirmo įrašo pirmo lauko reikšmę</summary>
	/// <typeparam name="T">Reikšmės tipas</typeparam><param name="sql">Užklausos tekstas</param><param name="key">Parametras</param><param name="val">Parametro reikšmė</param><returns>Reikšmė arba default, jei įrašo nėra ar reikšmė NULL</returns>
	public static async Task<T?> ExecScalar<T>(string sql, string key, object? val) => await Default.ExecuteScalar<T>(sql, key, val);

}

