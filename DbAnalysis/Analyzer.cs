using System;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Text.RegularExpressions;

using Sprache;

using Utils;
using DbAnalysis.Cache;
using DbAnalysis.Sources;
using DbAnalysis.Datasets;

namespace DbAnalysis
{
	public record SStatement (DataReturnStatement DataReturnStatement, Func<RequestContext, RequestContext> RequestContextUpdater);

	public record SProcedure (NamedTyped[] vars, SStatement[] body);

	public class AmbiguityException : Exception
	{
		public AmbiguityException (string Procedure, string ResultSetName, IEnumerable<string> ColumnNames)
			: base ($"Ambiguity in procedure \"{Procedure}\": in result set \"{ResultSetName}\" these columns are defined multiple times: {string.Join (", ", ColumnNames.Select (s => '"' + s + '"'))}.")
		{
		}
	}

	// A result column the analyzer has no type for. Every type in the report is one the
	// database was asked about; a column with none would reach the wrapper as a guess, and
	// there it is indistinguishable from a type that was really looked up.
	//
	// A call the analyzer could not type is what produces this, and there are two ways that
	// happens. They travel separately because the advice differs: a name that matches no
	// function is fixed by the search_path or by creating it, while a function that exists
	// and returns an unmapped type is fixed by teaching the type map. Reporting the second
	// as the first sends the reader to check a search_path that is already correct.
	public class UntypedColumnException : Exception
	{
		public IReadOnlyList<string> UnresolvedFunctions { get; }
		public IReadOnlyList<string> FunctionsWithUnmappedReturnType { get; }

		public UntypedColumnException (string Procedure, string ResultSetName, string ColumnName,
			IReadOnlyList<string> UnresolvedFunctions,
			IReadOnlyList<string> FunctionsWithUnmappedReturnType)
			: base (Describe (Procedure, ResultSetName, ColumnName, UnresolvedFunctions,
				FunctionsWithUnmappedReturnType))
		{
			this.UnresolvedFunctions = UnresolvedFunctions;
			this.FunctionsWithUnmappedReturnType = FunctionsWithUnmappedReturnType;
		}

		protected static string Describe (string Procedure, string ResultSetName, string ColumnName,
			IReadOnlyList<string> UnresolvedFunctions,
			IReadOnlyList<string> FunctionsWithUnmappedReturnType)
		{
			string Head = $"Column \"{ColumnName}\" of result set \"{ResultSetName}\" in procedure \"{Procedure}\" has no type";

			string Result = Head;

			if (UnresolvedFunctions.Count > 0)
			{
				Result += $": these names resolve to no function: {string.Join (", ", UnresolvedFunctions.Select (s => '"' + s + '"'))}."
					+ " A search_path that does not reach the function's schema resolves it the same way as one that does not exist.";
			}

			if (FunctionsWithUnmappedReturnType.Count > 0)
			{
				Result += (UnresolvedFunctions.Count > 0 ? " Also," : ":")
					+ $" these functions exist but return a type the analyzer has no mapping for: {string.Join (", ", FunctionsWithUnmappedReturnType.Select (s => '"' + s + '"'))}."
					+ " Add the type to the type map; the search_path is not the problem.";
			}

			return Result == Head ? Head + "." : Result;
		}
	}

	// A procedure the analyzer could not turn into a report entry, and why.
	// Every one of these means the generated wrapper lacks a method that the database has.
	// Kind is a category, so the same reason reads the same way across procedures; Detail
	// carries what is specific to this one and is what makes the end-of-run tally
	// actionable on its own, the per-procedure diagnostics having scrolled away by then.
	public record ProcedureFailure (string ProcDisplayName, string Kind, string Message,
		string Detail = null);

	public class Analyzer
	{
		// Procedures left out of the report by this run. A caller that generates code from
		// the report must treat a non-empty list as a failure: an omitted procedure is
		// indistinguishable in the report from one the database never had.
		public List<ProcedureFailure> Failures { get; } = new List<ProcedureFailure> ();

		protected DatabaseContext DatabaseContext;
		protected Dictionary<int, string> WordsCache;
		protected Parser<Sourced<string>> PDoubleQuotedString;
		protected Ref<SPolynom> PExpressionRefST;
		protected Parser<SPolynom> PExpressionST => PExpressionRefST.Get;
		public Parser<SProcedure> PProcedureST { get; }

		protected Parser<Sourced<string>> PAlphaNumericL
		{
			get
			{
				return i =>
				{
					if (WordsCache.TryGetValue (i.Position, out string Word))
					{
						int Len = Word.Length;
						return Result.Success (
							Word.SourcedTextSpan (Position.FromInput (i),
								new Position (i.Position + Word.Length, i.Line, i.Column + Word.Length), Word.Length),
							new CustomInput (i.Source, i.Position + Len, i.Line, i.Column + Len));
					}

					return Result.Failure<Sourced<string>> (i, "No word found", Array.Empty<string> ());
				};
			}
		}

		public Parser<Sourced<string>> SqlToken (string LineL)
		{
			if (LineL.All (c => char.IsLetterOrDigit (c) || c == '_'))
			{
				// to prevent cases like taking 'order' for 'or'
				// take all the letters, and then check
				return PAlphaNumericL
						.Where (s => s.Value == LineL)
						.SqlToken ()
					;
			}

			return Parse
					.IgnoreCase (LineL)
					.Text ()
					.ToLower ()
					.SqlToken ()
				;
		}

		// postfix ST means that the result is 'SQL token',
		// i.e. duly processes comments and whitespaces
		public Parser<Sourced<string>> AnyTokenST (params string[] Options)
		{
			Parser<Sourced<string>> Result = null;
			foreach (string[] Tokens in Options.Select (s => s.Split (' ', StringSplitOptions.RemoveEmptyEntries)))
			{
				Parser<Sourced<string>> Line = null;
				foreach (string Token in Tokens)
				{
					var PT = SqlToken (Token);
					Line = Line == null
							? PT
							: (from f in Line
								from n in PT
								select (f + " " + n).SourcedTextSpan (TextSpan.Range (f.TextSpan, n.TextSpan)))
						;
				}

				Result = Result == null
						? Line
						: Result.Or (Line)
					;
			}

			return Result;
		}

		// A function call's arguments as resolution reads them: each one's type, the
		// declared parameter it names where the call site named one, and whether it passes
		// a variadic array whole. Together they are what tells one overload of an
		// overloaded name from another.
		//
		// Every type may be null, and that is a state resolution is built to handle rather
		// than an error. An argument is an expression like any other, so evaluating it can
		// reach a name the surrounding context does not carry -- something a call site was
		// never asked to survive before, the arguments having been parsed and dropped. A
		// call whose value nothing reads has to keep analysing, so an argument that cannot
		// be typed contributes no constraint instead of failing the procedure.
		protected static IReadOnlyList<CallArgument> GetCallArguments (ParsedCallArgument[] Arguments,
			RequestContext Context)
		{
			CallArgument[] Result = new CallArgument[Arguments.Length];

			for (int i = 0; i < Arguments.Length; ++i)
			{
				PSqlType Type;

				try
				{
					Type = Arguments[i].Expression.GetResult (Context)?.Type?.Value;
				}
				catch
				{
					Type = null;
				}

				Result[i] = new CallArgument
				{
					Type = Type,
					Name = Arguments[i].Name?.Value,
					IsVariadicArray = Arguments[i].IsVariadicArray
				};
			}

			return Result;
		}

		protected Parser<CaseBase<T>> GetCase<T> (Parser<T> Then)
		{
			return
				from case_h in SqlToken ("case")
				from _2 in PExpressionST.Optional ()
				from branches in
				(
					from _1 in SqlToken ("when")
					from _2 in PExpressionST.CommaDelimitedST ().AtLeastOnce ()
					from _3 in SqlToken ("then")
					from value in Then
					select value
				).SpanSourced ().AtLeastOnce ()
				from else_c in
				(
					from _1 in SqlToken ("else")
					from value in PExpressionST
					select value
				).SpanSourced ().Optional ()
				from _3 in AnyTokenST ("end case", "end")
				select new CaseBase<T> (case_h, branches, else_c)
				;
		}

		public class KeyedType
		{
			public string given_as;
			public PSqlType key;

			public KeyedType (string given_as, PSqlType key)
			{
				this.given_as = given_as;
				this.key = key;
			}

			public override string ToString ()
			{
				return given_as;
			}
		}

		public class WordKeyedType
		{
			public string[] Words;
			public KeyedType Entry;

			public override string ToString ()
			{
				return Entry?.ToString () ?? "???";
			}
		}

		protected Parser<KeyedType> GroupByWord (
			IEnumerable<WordKeyedType> Types,
			int Skip = 0
			)
		{
			string NotFoundMessage = "No valid type name found";
			Parser<KeyedType> End = Types
				                        .Where (t => t.Words.Length == Skip)
				                        .Select (t => Parse.Return (t.Entry))
				                        .FirstOrDefault ()
			                        ?? SpracheUtils.Failure<KeyedType> (NotFoundMessage)
				;

			var Loo = Types
					.Where (t => t.Words.Length > Skip)
					.ToLookup (t => t.Words[Skip])
				;

			if (Loo.Count == 0)
			{
				return End;
			}

			Dictionary<string, Parser<KeyedType>> Map = Loo
				.ToDictionary (
					p => p.Key,
					p => GroupByWord (p, Skip + 1).Named (p.Key)
				);

			var FindWordST = PAlphaNumericL
					.Or (PDoubleQuotedString)
					.Or (Parse.Chars ('[', ']', '.').Select (c => c.ToString ()).SpanSourced ())
					.SqlToken ()
				;

			return i =>
			{
				var WordResult = FindWordST (i);
				if (WordResult.WasSuccessful
				    && !i.Equals (WordResult.Remainder)
				    && Map.TryGetValue (WordResult.Value.Value, out var Next)
				   )
				{
					return Next (WordResult.Remainder);
				}

				return End (i);
			};
		}

		// immediate, i.e. no comments or whitespace
		protected Parser<Sourced<string>> ReadKeywordL (params string[] ValuesL)
		{
			return PAlphaNumericL
					.Where (r => ValuesL.Any (v => v == r.Value))
				;
		}

		public Analyzer (DatabaseContext DatabaseContext)
		{
			this.DatabaseContext = DatabaseContext;
			PExpressionRefST = new Ref<SPolynom> ();

			// https://www.postgresql.org/docs/12/sql-syntax-lexical.html
			PDoubleQuotedString =
				from _1 in Parse.Char ('"')
				from s in Parse.CharExcept ('"')
					//.Or (Parse.Char ('\\').Then (c => Parse.AnyChar))
					.Or (Parse.String ("\"\"").Return ('"'))
					.Many ()
					.Text ()
					.SpanSourced ()
				from _2 in Parse.Char ('"')
				select s
				;

			// postfix ST means that the result is 'SQL token',
			// i.e. duly processes comments and whitespaces

			var PSingleQuotedString =
					from _1 in Parse.Char ('\'')
					from s in Parse.CharExcept ('\'')
						//.Or (Parse.Char ('\\').Then (c => Parse.AnyChar))
						.Or (Parse.String ("''").Return ('\''))
						.Many ()
						.Text ()
					from _2 in Parse.Char ('\'')
					select s
				;

			var PNull = ReadKeywordL ( "null");
			var PInteger = Parse.Number;
			var PDecimal =
				(
					from i in Parse.Number.Optional ()
					from frac in
					(
						from p in Parse.Char ('.').AtLeastOnce ()
						where p.Count () == 1
						from f in Parse.Number.Optional ()
						select p + f.GetOrElse ("")
					).Optional ()
					from exp in
					(
						from e in Parse.Chars ('e', 'E')
						from s in Parse.Chars ('+', '-').Optional ()
						from d in Parse.Number
						select $"{e}{s}{d}"
					).Optional ()
					where frac.IsDefined || exp.IsDefined
					select i.GetOrElse ("") + frac.GetOrElse ("")
					                        + exp.GetOrElse ("")
				).Span ()
				;

			var PBooleanLiteralST = AnyTokenST ("true", "false");

			// valid for column name
			var PColumnNameLST = PAlphaNumericL
					.Where (n => n.Value.NotROrT ())
					.Or (PDoubleQuotedString.ToLower ())
					.SqlToken ()
				;

			// valid for schema name
			//var PSchemaNameLST = PColumnNameLST;

			var PDirectColumnAliasLST = PAlphaNumericL
					.Where (n => !n.Value.IsKeyword ())
					.Or (PDoubleQuotedString.ToLower ())
					.SqlToken ()
				;

			var PAlphaNumericOrQuotedLST = PAlphaNumericL
					.Or (PDoubleQuotedString.ToLower ())
					.SqlToken ()
				;

			var PAsColumnAliasLST = PAlphaNumericOrQuotedLST;

			// direct or 'as'
			var PTableAliasLST = PColumnNameLST;

			// lowercase
			var PQualifiedIdentifierLST =
					from k1 in PColumnNameLST
					from kn in
					(
						from d in SqlToken (".")
						from n in PAlphaNumericOrQuotedLST
						select n
					).Many ()
					select k1.ToTrivialArray ().Concat (kn).ToArray ()
				;

			var PSignPrefix =
					from c in Parse.Chars ('+', '-').SpanSourced ()
					from sp in Parse.Chars ('+', '-').Or (Parse.WhiteSpace).Many ().Text ().SpanSourced ()
					let res = c.Value + sp.Value
					where !res.Contains ("--")
					select res.SourcedTextSpan (c, sp);

			Ref<FullSelectStatement> PFullSelectStatementRefST = new Ref<FullSelectStatement> ();

			var PParentsST = PExpressionRefST.Get.InParentsST ();
			var PBracketsST = PExpressionRefST.Get.InBracketsST ();

			var PBinaryAdditionOperatorsST = AnyTokenST ("+", "-");
			var PBinaryMultiplicationOperatorsST = AnyTokenST ("/", "*", "%");
			var PBinaryExponentialOperatorsST = AnyTokenST ("^");

			var PBinaryComparisonOperatorsST = AnyTokenST (
				">=", ">", "<=", "<>", "<", "=", "!=",
				"!~*",
				"!~~*",
				"!~~",
				"!~",
				"~~*",
				"~~",
				"~*",
				"~"
				);

			var PBinaryJsonOperatorsST = AnyTokenST (
				"->>", "->", "#>>", "#>"
			);

			var PArrayOperatorsST = AnyTokenST (
				"&&"
			);

			var PBinaryRangeOperatorsST = AnyTokenST (
				"like", "ilike"
			);

			var PBetweenOperatorST = SqlToken ("between");

			var PBinaryGeneralTextOperatorsST = AnyTokenST (
				"||"
			);

			// Bitwise XOR. gram.y has no rule of its own for it: '#' is a generic Op,
			// so it binds exactly like '||'. It has to be tried after the JSON path
			// operators '#>>' and '#>', which begin with the same character.
			var PBinaryBitwiseOperatorsST = AnyTokenST (
				"#"
			);

			var PBinaryIncludeOperatorsST = AnyTokenST (
				"in", "not in"
			);
			var PBinaryMatchingOperatorsST = AnyTokenST (
				"is not distinct from",
				"is distinct from",
				"is"
			);
			var PNullMatchingOperatorsST = AnyTokenST ("isnull", "notnull");

			// A binary operator rather than a postfix one, even though its right
			// operand only ever names a zone. As a binary it inherits precedence
			// handling from SPolynom's evaluator for free and the zone is simply the
			// next atomic; a PAtomicPostfixOptionalST entry would have to consume its
			// own right operand, and reaching for PExpressionRefST there risks
			// Parse.Ref's left-recursion throw.
			var PAtTimeZoneOperatorST = AnyTokenST ("at time zone");

			var PNegationST = AnyTokenST ("not");
			var PBinaryConjunctionST = AnyTokenST ("and");
			var PBinaryDisjunctionST = AnyTokenST ("or");

			// types

			// here: provide for
			// select '1979-12-07'::character varying;
			// vs
			// select '1979-12-07'::character "varying";

			// here: skip quoting for built-in types like 'timestamp with time zone'

			Parser<KeyedType> PTypeTitleST = GroupByWord (
				DatabaseContext.TypeMap.Map
					.Select (p => new WordKeyedType
					{
						Words = Regex.Matches (p.Key, @"\[|\]|\.|[^\s\[\]\.]+").Select (m => m.Value).ToArray (),
						Entry = new KeyedType (p.Key, p.Value)
					})
			);

			var PTypeST =
				(
					from t in PTypeTitleST
					from p in Parse.Number.SqlToken ()
						.CommaDelimitedST ()
						.InParentsST ()
						.Optional ()
					from _ps in AnyTokenST ("% rowtype").Optional ()
					from array in
						(
							from _1 in Parse.Char ('[').SqlToken ()
							from _2 in Parse.Char (']').SqlToken ()
							select 1
						)
						.AtLeastOnce ()
						.Optional ()
					select array.IsDefined
						? new KeyedType (t.given_as + "[]", t.key.ArrayType)
						: t
				).SpanSourced ()
				;

			var PSimpleTypeCastST =
					from op in Parse.String ("::").SqlToken ()
					from t in PTypeST
					select t
				;

			// COLLATE names a collation, never an expression, so this is a postfix
			// rather than a binary operator: it consumes an identifier of its own and
			// never reaches for PExpressionRefST, which is where Parse.Ref's
			// left-recursion throw lives. The name is parsed and dropped -- a collation
			// decides how values COMPARE, never what type they are, and the column name
			// a bare expression contributes stays the left operand's.
			var PCollateST =
					from op in SqlToken ("collate")
					from name in PQualifiedIdentifierLST
					select name
				;

			var PSelectFirstColumnST = PFullSelectStatementRefST.Get.InParentsST ()
				.Select<FullSelectStatement, Func<RequestContext, NamedTyped>> (fss => rc =>
					fss.GetTable (rc, false).Columns[0]
				);

			var PArrayST =
					from array_kw in SqlToken ("array")
					from body in PExpressionRefST.Get.CommaDelimitedST (true).InBracketsST ()
						.Select<IEnumerable<SPolynom>, Func<RequestContext, NamedTyped>> (arr =>
							rc =>
								arr.Select (it => it.GetResult (rc))
									.FirstOrDefault (nt => nt.Type.Value != DatabaseContext.TypeMap.Null) ??
								new NamedTyped (DatabaseContext.TypeMap.Null.SourcedTextSpan (array_kw.TextSpan)))
						.Or (PSelectFirstColumnST)
					select (Func<RequestContext, NamedTyped>)(rc =>
						body (rc).ToArray ().WithName (array_kw))
				;

			// An argument may name the declared parameter it binds to instead of taking the
			// one standing where it was written -- PostgreSQL's arrow, and the older
			// assignment spelling of the same thing. That is how a function with defaults
			// is called selectively, passing the fourth of five parameters without naming
			// the three in between.
			var PCallArgumentNamedST =
					from name in PAlphaNumericOrQuotedLST
					from arrow in AnyTokenST ("=>", ":=")
					from exp in PExpressionRefST.Get
					select new ParsedCallArgument { Name = name, Expression = exp }
				;

			// VARIADIC at a call site passes the variadic array whole instead of naming its
			// elements, so the value there is matched against the array type rather than
			// against the element type. It is a reserved word, so it can never be the
			// identifier an ordinary argument starts with.
			var PCallArgumentPositionalST =
					from variadic in SqlToken ("variadic").Optional ()
					from exp in PExpressionRefST.Get
					select new ParsedCallArgument
					{
						IsVariadicArray = variadic.IsDefined,
						Expression = exp
					}
				;

			// The arguments are carried out of the parse, not dropped: which overload of an
			// overloaded name the call means is decided from them and from nothing else, and
			// the name alone resolves to whichever overload the catalogue happens to order
			// last.
			//
			// Two shapes are refused here rather than left for resolution to interpret,
			// PostgreSQL refusing both as well -- and a procedure carrying one is dropped
			// and named, which is the honest answer for a call the database would not run
			// either.
			//
			// Positional arguments are a prefix: a named argument may not be followed by a
			// positional one, because a position after a name binds to nothing that can be
			// named. And VARIADIC may be written only on the last argument, which is what
			// lets one flag describe the whole call -- resolution reads it off the last
			// argument alone, so a VARIADIC standing anywhere else would be silently
			// scored as an ordinary positional argument.
			var PFunctionCallST =
					(
						from n in PQualifiedIdentifierLST
						from args in PCallArgumentNamedST
							.Or (PCallArgumentPositionalST)
							.CommaDelimitedST (true)
							.InParentsST ()
							.SqlToken ()
						select (Name: n, Arguments: args.Value.ToArray ())
					)
					.Where (c => c.Arguments
						        .SkipWhile (a => a.Name == null)
						        .All (a => a.Name != null)
					        && c.Arguments
						        .Take (Math.Max (0, c.Arguments.Length - 1))
						        .All (a => !a.IsVariadicArray))
				;

			//
			var PAsteriskSelectEntryST =
					from qual in
					(
						from qual in PQualifiedIdentifierLST
						from dot in Parse.Char ('.').SqlToken ()
						select qual
					).Optional ()
					from ast in Parse.Char ('*').SqlToken ()
					select (Func<RequestContext, IReadOnlyList<NamedTyped>>)(rc => rc.GetAsterisk (
						qual.IsDefined
							? qual.Get ().JoinDot () + ".*"
							: "*"
						))
				;

			// GROUPING SETS, ROLLUP, CUBE elements for GROUP BY
			var PGroupingElementST =
				(
					from kw in AnyTokenST ("grouping sets", "rollup", "cube")
					from _1 in SqlToken ("(")
					from sets in
					(
						(
							from _2 in SqlToken ("(")
							from exprs in PExpressionRefST.Get.CommaDelimitedST ().Optional ()
							from _3 in SqlToken (")")
							select 0
						)
						.Or (PExpressionRefST.Get.Return (0))
					).CommaDelimitedST ()
					from _4 in SqlToken (")")
					select 0
				)
				.Or (PExpressionRefST.Get.Return (0))
				;

			var PGroupByClauseOptionalST =
				(
					from kw_groupby in AnyTokenST ("group by")
					from grp in PGroupingElementST.CommaDelimitedST ()
					select 0
				).Optional ()
				;

			var PHavingClauseOptionalST =
				(
					from kw_groupby in SqlToken ("having")
					from cond in PExpressionRefST.Get
					select 0
				).Optional ()
				;

			var POrderByItemST =
				from exp in PExpressionRefST.Get
				from dir in AnyTokenST ("asc", "desc").Optional ()
				from nulls in AnyTokenST ("nulls first", "nulls last").Optional ()
				select exp
				;

			var POrderByClauseOptionalST =
				(
					from f in AnyTokenST ("order by")
					from items in POrderByItemST.CommaDelimitedST ()
					select 0
				).Optional ()
				;

			var PUnnestST =
					from f in AnyTokenST ("unnest")
					from _1 in AnyTokenST ("(")
					from exp in PExpressionRefST.Get
					from _3 in AnyTokenST (")")
					select (Func<RequestContext, NamedTyped>)(rc =>
						new NamedTyped (f, exp.GetResult (rc).Type.Select (t => t.BaseType)))
				;

			var PGenerateSeriesST =
					from f in AnyTokenST ("generate_series")
					from _1 in AnyTokenST ("(")
					from values in PExpressionRefST.Get.CommaDelimitedST ()
					from _3 in AnyTokenST (")")
					select (Func<RequestContext, NamedTyped>)(rc =>
						new NamedTyped (f, values.First ().GetResult (rc).Type))
				;

			var PCastST =
					from f in AnyTokenST ("cast")
					from _1 in AnyTokenST ("(")
					from exp in PExpressionRefST.Get
					from _as in AnyTokenST ("as")
					from type in PTypeST
					from _3 in AnyTokenST (")")
					select (Func<RequestContext, NamedTyped>)(rc =>
							exp.GetResult (rc).WithType (type.Value.key)
						)
				;

			var PBaseAtomicST =
					PNull.SqlToken ().ProduceType (DatabaseContext.TypeMap.Null)
						.Or (PDecimal.SqlToken ().ProduceType (DatabaseContext.TypeMap.Decimal))
						// PInteger must be or-ed after PDecimal
						.Or (PInteger.SqlToken ().ProduceType (DatabaseContext.TypeMap.Int))
						.Or (PBooleanLiteralST.ProduceType (DatabaseContext.TypeMap.Bool))
						.Or (PSingleQuotedString.SqlToken ().ProduceType (DatabaseContext.TypeMap.VarChar))
						.Or (PCastST)
						.Or (PParentsST.Select<SPolynom, Func<RequestContext, NamedTyped>> (p =>
							rc => p.GetResult (rc)))
						.Or (PFunctionCallST
							.Select<(Sourced<string>[] Name, ParsedCallArgument[] Arguments),
								Func<RequestContext, NamedTyped>> (
								p => rc =>
									rc.ModuleContext.GetFunction (p.Name, GetCallArguments (p.Arguments, rc))
							))
						// PQualifiedIdentifier must be or-ed after PFunctionCall
						.Or (PQualifiedIdentifierLST
							.Select<Sourced<string>[], Func<RequestContext, NamedTyped>> (p => rc =>
							{
								string Key = p.JoinDot ();
								return rc.NamedDict.TryGetValue (Key, out var V) ? V : throw new KeyNotFoundException ("Not found " + Key);
							}))
						.Or (PSelectFirstColumnST)
				;

			var PWhereClauseST =
					from kw_where in SqlToken ("where")
					from cond in PExpressionRefST.Get
					select 0
				;

			var PWhereClauseOptionalST = PWhereClauseST.Optional ();

			var PFilterWhereClauseOptionalST =
			(
				from kw_filter in SqlToken ("filter")
				from wh in PWhereClauseST.InParentsST ()
				select 0
			).Optional ();

			var PAtomicST =
					(
						from rn in AnyTokenST ("row_number", "rank", "dense_rank")
						from _1 in AnyTokenST ("( ) over (")
						from _2 in
						(
							from _3 in AnyTokenST ("partition by")
							from _4 in PExpressionRefST.Get.CommaDelimitedST ()
							select 0
						).Optional ()
						from _5 in POrderByClauseOptionalST
						from _6 in SqlToken (")")
						// here: PFilterWhereClauseOptionalST?
						select (Func<RequestContext, NamedTyped>)
							(rc => new NamedTyped (rn, DatabaseContext.TypeMap.BigInt.SourcedCalculated (rn)))
					)
					.Or (
						from f in AnyTokenST ("lag", "lead", "first_value", "last_value", "nth_value")
						from args in PExpressionRefST.Get.CommaDelimitedST ().InParentsST ()
						where args.Count () >= 1 && args.Count () <= 3
						from _1 in AnyTokenST ("over (")
						from _2 in
						(
							from _3 in AnyTokenST ("partition by")
							from _4 in PExpressionRefST.Get.CommaDelimitedST ()
							select 0
						).Optional ()
						from _5 in POrderByClauseOptionalST
						from _6 in SqlToken (")")
						select (Func<RequestContext, NamedTyped>)(rc =>
						{
							return args.First ().GetResult (rc).WithName (f);
						})
					)
					.Or (
						from f in AnyTokenST ("sum", "min", "max", "avg")
						from _1 in SqlToken ("(")
						from _2 in SqlToken ("distinct").Optional ()
						from exp in PExpressionRefST.Get
						from _3 in SqlToken (")")
						from filter in PFilterWhereClauseOptionalST
						select (Func<RequestContext, NamedTyped>)(rc =>
						{
							var Result = exp.GetResult (rc);

							switch (f.Value)
							{
								case "sum":
									switch (Result.Type.Value.NumericLevel)
									{
										case PSqlType.NumericOrderLevel.Int:
										case PSqlType.NumericOrderLevel.SmallInt:
											Result = Result.WithType (DatabaseContext.TypeMap.BigInt);
											break;

										case PSqlType.NumericOrderLevel.BigInt:
											Result = Result.WithType (DatabaseContext.TypeMap.Decimal);
											break;
									}

									break;

								case "avg":
									switch (Result.Type.Value.NumericLevel)
									{
										case PSqlType.NumericOrderLevel.Int:
										case PSqlType.NumericOrderLevel.SmallInt:
										case PSqlType.NumericOrderLevel.BigInt:
											Result = Result.WithType (DatabaseContext.TypeMap.Decimal);
											break;
									}

									break;
							}

							return Result.WithName (f);
						})
					)
					.Or (
						from f in SqlToken ("count")
						from _1 in SqlToken ("(")
						from _2 in SqlToken ("distinct").Optional ()
						from exp in PAsteriskSelectEntryST.Return (0).Or (PExpressionRefST.Get.Return (0))
						from _3 in SqlToken (")")
						from _8 in
						(
							from _4 in AnyTokenST ("over (")
							from _5 in
							(
								from _6 in AnyTokenST ("partition by")
								from _7 in PExpressionRefST.Get.CommaDelimitedST ()
								select 0
							).Optional ()
							from _9 in SqlToken (")")
							select 0
						).Optional ()
						from filter in PFilterWhereClauseOptionalST
						select (Func<RequestContext, NamedTyped>)(rc =>
							new NamedTyped (f, DatabaseContext.TypeMap.BigInt.SourcedCalculated (f)))
					)
					.Or (
						from f in SqlToken ("array_agg")
						from _1 in SqlToken ("(")
						from _2 in SqlToken ("distinct").Optional ()
						from exp in PExpressionRefST.Get
						from ord in POrderByClauseOptionalST
						from _3 in SqlToken (")")
						from filter in PFilterWhereClauseOptionalST
						select (Func<RequestContext, NamedTyped>)(rc => exp.GetResult (rc).ToArray ().WithName (f))
					)
					.Or (
						from f in SqlToken ("string_agg")
						from _1 in SqlToken ("(")
						from _2 in SqlToken ("distinct").Optional ()
						from exp in PExpressionRefST.Get
						from _c in SqlToken (",")
						from delim in PExpressionRefST.Get
						from ord in POrderByClauseOptionalST
						from _3 in SqlToken (")")
						from filter in PFilterWhereClauseOptionalST
						select (Func<RequestContext, NamedTyped>)(rc =>
							new NamedTyped (f, DatabaseContext.TypeMap.Text.SourcedCalculated (f)))
					)
					.Or (
						from f in AnyTokenST ("percentile_cont", "percentile_disc")
						from frac in PExpressionRefST.Get.InParentsST ()
						from _1 in AnyTokenST ("within group (")
						from _2 in SqlToken ("order by")
						from ord in POrderByItemST
						from _3 in SqlToken (")")
						select (Func<RequestContext, NamedTyped>)(rc =>
							new NamedTyped (f, DatabaseContext.TypeMap.Float.SourcedCalculated (f)))
					)
					.Or (
						from f in SqlToken ("mode")
						from _0 in AnyTokenST ("( )")
						from _1 in AnyTokenST ("within group (")
						from _2 in SqlToken ("order by")
						from ord in POrderByItemST
						from _3 in SqlToken (")")
						select (Func<RequestContext, NamedTyped>)(rc =>
							ord.GetResult (rc).WithName (f))
					)
					.Or (
						from f in AnyTokenST ("bool_and", "bool_or", "every")
						from exp in PExpressionRefST.Get.InParentsST ()
						select (Func<RequestContext, NamedTyped>)(rc =>
							new NamedTyped (f, DatabaseContext.TypeMap.Bool.SourcedCalculated (f)))
					)
					.Or (
						from f in AnyTokenST ("json_agg", "jsonb_agg")
						from _1 in SqlToken ("(")
						from _2 in SqlToken ("distinct").Optional ()
						from exp in PExpressionRefST.Get
						from ord in POrderByClauseOptionalST
						from _3 in SqlToken (")")
						from filter in PFilterWhereClauseOptionalST
						select (Func<RequestContext, NamedTyped>)(rc =>
							new NamedTyped (f, (f.Value == "json_agg" ? DatabaseContext.TypeMap.Json : DatabaseContext.TypeMap.Jsonb)
								.SourcedCalculated (f)))
					)
					.Or (
						from f in SqlToken ("json_object_agg")
						from args in PExpressionRefST.Get.CommaDelimitedST ().InParentsST ()
						where args.Count () == 2
						select (Func<RequestContext, NamedTyped>)(rc =>
							new NamedTyped (f, DatabaseContext.TypeMap.Json.SourcedCalculated (f)))
					)
					.Or (
						from f in SqlToken ("jsonb_object_agg")
						from args in PExpressionRefST.Get.CommaDelimitedST ().InParentsST ()
						where args.Count () == 2
						select (Func<RequestContext, NamedTyped>)(rc =>
							new NamedTyped (f, DatabaseContext.TypeMap.Jsonb.SourcedCalculated (f)))
					)
					.Or (
						from f in SqlToken ("enum_range")
						from exp in PExpressionRefST.Get.InParentsST ()
						select (Func<RequestContext, NamedTyped>)(rc => exp.GetResult (rc).ToArray ().WithName (f))
					)
					.Or (PUnnestST)
					.Or (PGenerateSeriesST)
					.Or (
						from f in SqlToken ("coalesce")
						from _1 in SqlToken ("(")
						from exp in PExpressionRefST.Get
						from _2 in SqlToken (",")
						from subst in PExpressionRefST.Get
						from _3 in SqlToken (")")
						select (Func<RequestContext, NamedTyped>)(rc =>
						{
							var ExpRes = exp.GetResult (rc);
							return (ExpRes.Type.Value == DatabaseContext.TypeMap.Null ? subst.GetResult (rc) : ExpRes)
								.WithName (f);
						})
					)
					.Or (
						from f in AnyTokenST ("greatest", "least")
						from args in PExpressionRefST.Get.CommaDelimitedST ().InParentsST ()
						where args.Count () >= 2
						select (Func<RequestContext, NamedTyped>)(rc =>
						{
							return args.First ().GetResult (rc).WithName (f);
						})
					)
					.Or (
						from f in SqlToken ("nullif")
						from args in PExpressionRefST.Get.CommaDelimitedST ().InParentsST ()
						where args.Count () == 2
						select (Func<RequestContext, NamedTyped>)(rc =>
						{
							return args.First ().GetResult (rc).WithName (f);
						})
					)
					.Or (
						// value specified by a keyword
						from kw in PAlphaNumericL.SqlToken ()
						let type = kw.Value.GetExpressionType ()
						where type != null
						select (Func<RequestContext, NamedTyped>)(rc =>
							new NamedTyped (kw,
								DatabaseContext.GetTypeForName ("pg_catalog", type).SourcedCalculated (kw)))
					)
					.Or (
						(
							from kw in AnyTokenST ("all", "any", "some")
							from exp in PExpressionRefST.Get.Return (0)
								.Or (PFullSelectStatementRefST.Get.Return (0))
								.InParentsST ()
							select 0
						).ProduceType (DatabaseContext.TypeMap.Null)
					)
					.Or (
						(
							from kw in SqlToken ("exists")
							from exp in PExpressionRefST.Get.Return (0)
								.Or (PFullSelectStatementRefST.Get.Return (0))
								.InParentsST ()
							select 0
						).ProduceType (DatabaseContext.TypeMap.Bool)
					)
					.Or (
						from case_c in GetCase (PExpressionRefST.Get)
						select (Func<RequestContext, NamedTyped>)(rc => new NamedTyped (
							case_c.ElseC.GetOrDefault ()?.Value.GetResult (rc).Name
							?? case_c.CaseH,
							case_c.Branches.First ().Value.GetResult (rc).Type
						))
					)
					.Or (
						(
							from kw_ext in SqlToken ("extract")
							from p in (
								from kw_part in AnyTokenST ("century", "day", "decade", "dow", "doy", "epoch", "hour",
									"isodow", "isoyear", "microseconds", "millennium", "milliseconds", "minute",
									"month", "quarter", "second", "timezone", "timezone_hour", "timezone_minute",
									"week", "year")
								from _from in SqlToken ("from")
								from exp in PExpressionRefST.Get
								select 0
							).InParentsST ()
							select (Func<RequestContext, NamedTyped>)(rc =>
								new NamedTyped (kw_ext, DatabaseContext.TypeMap.Decimal.SourcedCalculated (kw_ext)))
						)
					)
					.Or (PArrayST)
					.Or (PExpressionRefST.Get.CommaDelimitedST ().InParentsST () // ('one', 'two', 'three')
						.Where (r => r.Count () > 1)
						.ProduceType (DatabaseContext.TypeMap.Record))
					.Or ( // interval '90 days'
						(
							from t in PTypeST
							from v in PSingleQuotedString.SqlToken ()
							select t.Select (kt => kt.key)
						).ProduceType () // here: get default column name
					)
					.Or (PBaseAtomicST)
				;

			var PAtomicPrefixGroupOptionalST =
					PSignPrefix.SqlToken ()
						.Or (PNegationST)
						.Many ()
						.Optional ()
				;

			var PTakePropertyST =
					from _1 in SqlToken (".")
					from prop in PColumnNameLST
					select prop
				;

			var PAtomicPostfixOptionalST =
					PBracketsST.Select (b => new OperatorProcessor (PSqlOperatorPriority.None, false,
							(l, r) => rc =>
							{
								var NamedTyped = l (rc);
								return NamedTyped.WithType (NamedTyped.Type.Select (t => t.BaseType));
							}))
						.Or (PSimpleTypeCastST.Select (tc => new OperatorProcessor (PSqlOperatorPriority.Typecast,
							false,
							(l, r) => rc => l (rc).WithType (tc.Select (t => t.key)))))
						.Or (PCollateST.Select (c => new OperatorProcessor (PSqlOperatorPriority.Collate,
							false,
							(l, r) => rc => l (rc))))
						.Or (PNullMatchingOperatorsST.Select (m => new OperatorProcessor (PSqlOperatorPriority.Is,
							false,
							(l, r) => rc => new NamedTyped (DatabaseContext.TypeMap.Bool.SourcedCalculated (m)))))
						.Or (PTakePropertyST.Select (prop => new OperatorProcessor (PSqlOperatorPriority.Unary, false,
							(l, r) => rc =>
							{
								var Parent = l (rc);
								var CompositeType = Parent.Type.Value;

								if (CompositeType.PropertiesDict == null ||
								    !CompositeType.PropertiesDict.TryGetValue (prop.Value, out var Property))
								{
									throw new InvalidOperationException (
										$"Line {prop?.TextSpan?.Start.Line}, column {prop?.TextSpan?.Start.Column}, type {CompositeType} does not have property {prop?.Value ?? "???"}");
								}

								return new NamedTyped (prop,
									Property.Type.SourcedCompositeType (CompositeType.Schema, CompositeType.OwnName,
										prop.Value));
							})))
						.Many ()
						.Optional ()
				;

			var PBinaryOperatorsST =
					PBinaryJsonOperatorsST.Select (b => new OperatorProcessor (PSqlOperatorPriority.General,
							true,
							OperatorProcessor.GetForBinaryOperator (DatabaseContext.TypeMap, b)))
						.Or (PBinaryMultiplicationOperatorsST.Select (b => new OperatorProcessor (
							PSqlOperatorPriority.MulDiv,
							true,
							OperatorProcessor.GetForBinaryOperator (DatabaseContext.TypeMap, b))))
						.Or (PBinaryAdditionOperatorsST.Select (b => new OperatorProcessor (PSqlOperatorPriority.AddSub,
							true,
							OperatorProcessor.GetForBinaryOperator (DatabaseContext.TypeMap, b))))
						.Or (PBinaryExponentialOperatorsST.Select (b => new OperatorProcessor (PSqlOperatorPriority.Exp,
							true,
							OperatorProcessor.GetForBinaryOperator (DatabaseContext.TypeMap, b))))
						.Or (PBinaryComparisonOperatorsST.Select (b => new OperatorProcessor (
							PSqlOperatorPriority.Comparison, true,
							OperatorProcessor.ProduceType (b, DatabaseContext.TypeMap.Bool))))
						.Or (PBinaryIncludeOperatorsST.Select (b => new OperatorProcessor (
							PSqlOperatorPriority.In, true,
							OperatorProcessor.ProduceType (b, DatabaseContext.TypeMap.Bool))))
						.Or (PBinaryRangeOperatorsST.Select (b => new OperatorProcessor (PSqlOperatorPriority.Like,
							true,
							OperatorProcessor.ProduceType (b, DatabaseContext.TypeMap.Bool))))
						.Or (PBinaryMatchingOperatorsST.Select (b => new OperatorProcessor (PSqlOperatorPriority.Is,
							true,
							OperatorProcessor.ProduceType (b, DatabaseContext.TypeMap.Bool))))
						.Or (PBinaryConjunctionST.Select (b => new OperatorProcessor (PSqlOperatorPriority.And, true,
							OperatorProcessor.ProduceType (b, DatabaseContext.TypeMap.Bool), IsAnd: true)))
						.Or (PBinaryDisjunctionST.Select (b => new OperatorProcessor (PSqlOperatorPriority.Or, true,
							OperatorProcessor.ProduceType (b, DatabaseContext.TypeMap.Bool))))
						.Or (PArrayOperatorsST.Select (b => new OperatorProcessor (PSqlOperatorPriority.ArrayOverlap, true,
							OperatorProcessor.ProduceType (b, DatabaseContext.TypeMap.Bool))))
						.Or (PBinaryGeneralTextOperatorsST.Select (b => new OperatorProcessor (
							PSqlOperatorPriority.General, true,
							OperatorProcessor.GetForBinaryOperator (DatabaseContext.TypeMap, b))))
						.Or (PBinaryBitwiseOperatorsST.Select (b => new OperatorProcessor (
							PSqlOperatorPriority.General, true,
							OperatorProcessor.GetForBinaryOperator (DatabaseContext.TypeMap, b))))
						.Or (PBetweenOperatorST.Select (b => new OperatorProcessor (PSqlOperatorPriority.Between, true,
							OperatorProcessor.ProduceType (b, DatabaseContext.TypeMap.Bool), true)))
						// The zone operand is parsed and then dropped: it cannot affect the
						// result type. The LEFT type does, and the flip is not cosmetic -- a
						// bare expression's inferred type becomes the CLR type of the
						// generated result-set property.
						.Or (PAtTimeZoneOperatorST.Select (b => new OperatorProcessor (
							PSqlOperatorPriority.AtTimeZone, true,
							(l, r) => rc =>
							{
								NamedTyped Left = l (rc);

								return Left.WithType (Left.Type.Select (t =>
									PSqlUtils.GetAtTimeZoneResultType (DatabaseContext.TypeMap, t)));
							})))
				;

			var PPolynomST =
					from pref1 in PAtomicPrefixGroupOptionalST
					from at1 in PAtomicST
					from post1 in PAtomicPostfixOptionalST
					from rest in
					(
						from op in PBinaryOperatorsST

						from prefN in PAtomicPrefixGroupOptionalST
						from atN in PAtomicST
						from postN in PAtomicPostfixOptionalST
						select new { op, atN, postN }
					).Many ()
					select new SPolynom
					{
						Operators = rest.Select (e => e.op).ToList (),
						Operands = new SPolynom.Operand { Atomic = at1, Postfixes = post1 }.ToTrivialArray ()
							.Concat (rest.Select (e => new SPolynom.Operand { Atomic = e.atN, Postfixes = e.postN }))
							.ToList ()
					}
				;

			PExpressionRefST.Parser = PPolynomST;

			//
			var PSingleSelectEntryST =
					from exp in PExpressionRefST.Get
					from alias_cl in
						(
							from kw_as in AnyTokenST ("as")
							from id in PAsColumnAliasLST
							select id
						)
						.Or
						(
							PDirectColumnAliasLST
						).Optional ()
					select (Func<RequestContext, IReadOnlyList<NamedTyped>>)(rc =>
							{
								var nt = exp.GetResult (rc);
								var res = alias_cl.IsDefined
									? nt.WithName (alias_cl.Get ())
									: nt;

								return res.ToTrivialArray ();
							}
						)
				;

			var PSelectListST =
					PAsteriskSelectEntryST
						.Or (PSingleSelectEntryST)
						.CommaDelimitedST ()
						.Select<IEnumerable<Func<RequestContext, IReadOnlyList<NamedTyped>>>, Func<RequestContext, IReadOnlyList<NamedTyped>>> (
							list => rc => list
								.SelectMany (e => e (rc))
								.ToArray ()
							)
				;

			Func<IEnumerable<string>, Parser<IOption<Sourced<string>>>> PTableAliasClauseOptionalST = excl =>
				(
					from kw_as in SqlToken ("as").Optional ()
					from id in PTableAliasLST
					where kw_as.IsDefined || excl == null || excl.All (s => s != id.Value)
					select id
				).Optional ()
				;

			var PValuesClauseST =
				(
					from _1 in SqlToken ("values")
					from v in PExpressionRefST.Get
						.Or (SqlToken ("default").Return (new SPolynom ()))
						.SpanSourced ()
						.CommaDelimitedST ()
						.InParentsST ()
						.CommaDelimitedST ()
					select v.First ()
				).SpanSourced ()
				;

			var PValuesSourceST =
					from v in PValuesClauseST.InParentsST ()
					from kw_as in SqlToken ("as").Optional ()
					from table_name in
						PTableAliasLST // here: use PTableAliasClauseOptionalST to exclude selected keywords
					from column_names in PColumnNameLST.CommaDelimitedST ().InParentsST ().Optional ()
					select new ValuesBlock (v.Value.ToArray (),
						table_name,
						column_names.GetOrEmpty ())
				;

			var PFromTableExpressionST =
					from table in
					(
						PUnnestST.Select<Func<RequestContext, NamedTyped>, ITableRetriever> (p =>
								new UnnestTableRetriever (p))
							.Or (PGenerateSeriesST.Select<Func<RequestContext, NamedTyped>, ITableRetriever> (p =>
								new GenerateSeriesTableRetriever (p)))
							// or-ed after unnest
							.Or (PFunctionCallST.Select (qi => new NamedTableRetriever (qi.Name.Values ()) // stub
							))
							// or-ed after function calls
							.Or (PQualifiedIdentifierLST.Select (qi => new NamedTableRetriever (qi.Values ())))
							.Or (PFullSelectStatementRefST.Get.InParentsST ())
							.Or (PValuesSourceST)
					)
					from alias_cl in PTableAliasClauseOptionalST (
						new[]
						{
							"loop", "on", "inner", "left", "right", "cross", "join", "where", "group", "order", "limit",
							"having"
						}
					) // stub, for cases like 'for ... in select * from mytable loop ... end loop'
					from column_names in PColumnNameLST.CommaDelimitedST ().InParentsST ().Optional () // table alias with column names: AS alias(col1, col2, ...)
					select new FromTableExpression (table, alias_cl.GetOrDefault (), column_names.GetOrEmpty ())
				;

			var PFromClauseOptionalST =
				(
					from kw_from in AnyTokenST ("from", "using")
					from t1 in PFromTableExpressionST
					from tail in
						(
							from kw_joinN in AnyTokenST ("join", "inner join", "left join", "right join", "full join",
								"left outer join", "right outer join", "full outer join"
								)
							from lat in SqlToken ("lateral").Optional ()
							from tN in PFromTableExpressionST
							from kw_onN in SqlToken ("on")
							from condexpN in PExpressionRefST.Get
							select tN
						)
						.Or (
							from kw_joinN in AnyTokenST ("cross join", ",")
							from lat in SqlToken ("lateral").Optional ()
							from tN in PFromTableExpressionST
							select tN
						)
						.Many ()
					select t1.ToTrivialArray ().Concat (tail).ToArray ()
				).Optional ()
				;

			var POrdinarySelectSTFunc = (string action) =>
					from kw_select in SqlToken (action)
					from distinct in
					(
						from _1 in SqlToken ("distinct")
						from _2 in
						(
							from _3 in SqlToken ("on")
							// DISTINCT ON ( expression [, ...] ): a comma-separated LIST. Reading only
							// the first expression fails at the comma, and a failure there drops the
							// whole procedure rather than the clause.
							from _4 in PExpressionRefST.Get.CommaDelimitedST ().InParentsST ()
							select 0
						).Optional ()
						select 0
					).Optional ()
					from list in PSelectListST
					from into_t1 in
					(
						from _1 in SqlToken ("into")
						from _2 in PQualifiedIdentifierLST.CommaDelimitedST ()
						select 0
					).Optional ()
					from from_cl in PFromClauseOptionalST
					from into_t2 in
					(
						from _1 in SqlToken ("into")
						from _2 in PQualifiedIdentifierLST.CommaDelimitedST ()
						select 0
					).Optional ()
					from _w in PWhereClauseOptionalST
					from _g in PGroupByClauseOptionalST
					from _h in PHavingClauseOptionalST
					select new OrdinarySelect (list, from_cl)
				;

			var POrdinarySelectST = POrdinarySelectSTFunc ("select");

			// FOR { UPDATE | NO KEY UPDATE | SHARE | KEY SHARE } [ OF table_name [, ...] ] [ NOWAIT | SKIP LOCKED ]
			// Multiple locking clauses may follow one another.
			var PSelectLockingClauseST =
				from kw_for in SqlToken ("for")
				from strength in AnyTokenST ("no key update", "key share", "update", "share")
				from of_tables in
				(
					from _1 in SqlToken ("of")
					from _2 in PQualifiedIdentifierLST.CommaDelimitedST ()
					select 0
				).Optional ()
				from wait_policy in AnyTokenST ("nowait", "skip locked").Optional ()
				select 0
				;

			var PSelectTailOptionalST =
			(
				from ord in POrderByClauseOptionalST
				from limit in
				(
					from kw in SqlToken ("limit")
					from size in PExpressionRefST.Get.Return (0)
						.Or (SqlToken ("limit").Return (0))
					select 0
				).Optional ()
				from offset in
				(
					from kw in SqlToken ("offset")
					from size in PExpressionRefST.Get
					select 0
				).Optional ()
				from locking in PSelectLockingClauseST.Many ()
				select 0
			).Optional ();

			var PPerformST =
					from p in POrdinarySelectSTFunc ("perform")
					from t in PSelectTailOptionalST
					select 0
				;

			var PSelectST =
					from seq in POrdinarySelectST
						.DelimitedBy (AnyTokenST ("union all", "union", "except", "subtract"))
						.Select (ss => ss.ToArray ())
					from tail in PSelectTailOptionalST
					select new SelectStatement (seq[0].List, seq[0].FromClause.GetOrDefault ())
				;

			// Forward reference for data-modifying statements inside CTE bodies
			// (INSERT/UPDATE/DELETE with RETURNING — PostgreSQL "data-modifying CTEs").
			// It carries the statement's RETURNING shape rather than discarding it: a
			// data-modifying CTE is a SOURCE, and its RETURNING list is its column list.
			Ref<FullSelectStatement> PCteLevelDmlRefST = new Ref<FullSelectStatement> ();

			var PCteLevelST =
					from name in PColumnNameLST
					from kw_as in SqlToken ("as")
					from select_exp in
						PSelectST.InParentsST ()
						.Or (PCteLevelDmlRefST.Get.InParentsST ().Select (dml => dml == null
							? null
							// Resolved through the whole FullSelectStatement rather than its
							// body alone, so a WITH nested inside the data-modifying
							// statement is still in scope when its RETURNING list is typed.
							: new SelectStatement (rc => dml.GetTable (rc).Columns, null)))
					select select_exp != null
						? new SelectStatement (select_exp, name)
						// A data-modifying statement with no RETURNING contributes no
						// columns. It is still a legal CTE -- the query around it may count
						// its rows -- so this is an empty column list rather than a refusal.
						: new SelectStatement (rc => Array.Empty<NamedTyped> (), null, name)
				;

			var PCteTopOptionalST =
				(
					from kw_with in SqlToken ("with")
					from kw_recursive in SqlToken ("recursive").Optional ()
					from levels in PCteLevelST.CommaDelimitedST ()
					select levels
				).Optional ()
				;

			var PSelectFullST =
					from cte in PCteTopOptionalST
					from select_body in PSelectST
					select new FullSelectStatement (cte, select_body)
				;
			PFullSelectStatementRefST.Parser = PSelectFullST;

			// RETURNING output_list [ INTO target [, ...] ], shared by INSERT, UPDATE and DELETE.
			// Yields the RETURNING list, which is the statement's result shape. INTO only moves
			// the returned row into PL/pgSQL variables and leaves that shape as it is.
			var PReturningClauseOptionalST =
				(
					from _1 in SqlToken ("returning")
					from _sel in PSelectListST
					from _into in
					(
						from _1 in SqlToken ("into")
						from _2 in PQualifiedIdentifierLST.CommaDelimitedST ()
						select 0
					).Optional ()
					select _sel
				).Optional ()
				;

			var PInsertFullST =
					// insert
					from cte in PCteTopOptionalST
					from _1 in AnyTokenST ("insert into")
					from table_name in PQualifiedIdentifierLST
					from _3 in PColumnNameLST.CommaDelimitedST ().AtLeastOnce ()
						.InParentsST ()
						.Optional ()
					from _4 in PValuesClauseST.Return (0)
						.Or (PSelectST.Return (0))
					from conflict in
					(
						from _on in AnyTokenST ("on conflict")
						from trg in PExpressionRefST.Get.CommaDelimitedST ().InParentsST ().Optional ()
						from conflict_where in PWhereClauseOptionalST
						from _1 in SqlToken ("do")
						from act in SqlToken ("nothing").Return (0)
							.Or (
								from act in AnyTokenST ("update set")
								from _set in
								(
									from col in PQualifiedIdentifierLST
									from eq in SqlToken ("=")
									from val in PExpressionRefST.Get
									select 0
								).CommaDelimitedST ()
								from wh in PWhereClauseOptionalST
								select 0
							)
						select 0
					).Optional ()
					from returning in PReturningClauseOptionalST
					select returning.IsDefined
						? new FullSelectStatement (null,
							new SelectStatement (returning.Get (),
								new FromTableExpression (new NamedTableRetriever (table_name.Values ()), null).ToTrivialArray ()))
						: null
				;

			var PDeleteFullST =
					// delete
					from cte in PCteTopOptionalST
					from _1 in AnyTokenST ("delete from")
					from table_name in PQualifiedIdentifierLST
					from al in PTableAliasClauseOptionalST (null)
					from _3 in PFromClauseOptionalST
					from _4 in PWhereClauseOptionalST
					from returning in PReturningClauseOptionalST
					select returning.IsDefined
						? new FullSelectStatement (null,
							new SelectStatement (returning.Get (),
								new FromTableExpression (new NamedTableRetriever (table_name.Values ()), null).ToTrivialArray ()))
						: null
				;

			var PTruncateFullST =
					// delete
					from _1 in AnyTokenST ("truncate table")
					from table_name in PQualifiedIdentifierLST
					select 0
				;

			var PUpdateFullST =
					// update
					from cte in PCteTopOptionalST
					from _1 in SqlToken ("update")
					from table_name in PQualifiedIdentifierLST
					from al in PTableAliasClauseOptionalST ("set".ToTrivialArray ())
					from _3 in SqlToken ("set")
					from _4 in
					(
						from _1 in PQualifiedIdentifierLST
						from _2 in SqlToken ("=")
						from _3 in PExpressionRefST.Get
						select 0
					).CommaDelimitedST ().AtLeastOnce ()
					from _5 in PFromClauseOptionalST
					from _6 in PWhereClauseOptionalST
					from returning in PReturningClauseOptionalST
					select returning.IsDefined
						? new FullSelectStatement (null,
							new SelectStatement (returning.Get (),
								new FromTableExpression (new NamedTableRetriever (table_name.Values ()), null).ToTrivialArray ()))
						: null
				;

			var POpenDatasetST =
					from kw_open in SqlToken ("open")
					from name in PColumnNameLST
					from _cm1 in SpracheUtils.AllCommentsST ()
					from kw_for in SqlToken ("for")
					from _cm2 in SpracheUtils.AllCommentsST ()
					select new OpenDataset (name.Value, _cm2.ToArray ())
				;

			var PFullReturnableST = PSelectFullST
				.Or (PInsertFullST)
				.Or (PUpdateFullST)
				.Or (PDeleteFullST);

			// Resolve CTE DML body Ref — allows INSERT/UPDATE/DELETE inside CTE parentheses.
			// Each of these yields the statement's RETURNING shape, or null when it has no
			// RETURNING clause at all.
			PCteLevelDmlRefST.Parser = PInsertFullST
				.Or (PUpdateFullST)
				.Or (PDeleteFullST);

			var PDataReturnStatementST =
					from open in POpenDatasetST
					from p_select in PFullReturnableST
					select new DataReturnStatement (open, p_select)
				;

			var PCreateTempTableST =
					from _1 in SqlToken ("create")
					from _2 in SqlToken ("global").Optional ()
					from _3 in AnyTokenST ("temporary", "temp")
					from _4 in SqlToken ("table")
					from name in PColumnNameLST
					from a_5 in
						(
							from _1 in AnyTokenST ("on commit")
							from _2 in AnyTokenST ("preserve rows")
								.Or (AnyTokenST ("delete rows"))
								.Or (AnyTokenST ("drop"))
							select 0
						).Optional ()
					from _6 in SqlToken ("as")
					from drs in PFullReturnableST
					select new { name, drs }
				;

			//
			Ref<SStatement[]> PInstructionRefST = new Ref<SStatement[]> ();

			var PLoopST =
					from _1 in SqlToken ("loop")
					from ins in PInstructionRefST.Get.AtLeastOnce ()
					from _2 in AnyTokenST ("end loop")
					select ins.SelectMany (e => e).ToArray ()
				;

			var PLoopExST =
					from header in
					(
						(
							from _1 in SqlToken ("while")
							from _2 in PExpressionRefST.Get
							select 0
						)
						.Or
						(
							from _1 in SqlToken ("for")
							from _2 in PColumnNameLST
							from _3 in SqlToken ("in")
							from _4 in SqlToken ("reverse").Optional ()
							from in_c in
								(
									from _5 in PExpressionRefST.Get
									from _6 in SqlToken ("..")
									from _7 in PExpressionRefST.Get
									from _8 in
									(
										from _1 in SqlToken ("by")
										from _2 in PExpressionRefST.Get
										select 0
									).Optional ()
									select 0
								)
								.Or (PFullSelectStatementRefST.Get.Return (0))
								// just one level of () is provided currently
								.Or (PFullSelectStatementRefST.Get.InParentsST ().Return (0))
							select 0
						)
						.Or
						(
							from _1 in SqlToken ("foreach")
							from _2 in PColumnNameLST
							from _3 in
							(
								from _4 in SqlToken ("slice")
								from _5 in PExpressionRefST.Get
								select 0
							).Optional ()
							from _6 in AnyTokenST ("in array")
							from _7 in PExpressionRefST.Get
							select 0
						)
					).Optional ()
					from body in PLoopST
					select body
				;

			var PExceptionBlockST =
					from _exc in SqlToken ("exception")
					from _blocks in
					(
						from _when in SqlToken ("when")
						from _stat in SqlToken ("sqlstate").Optional ()
						from _cond in PExpressionRefST.Get
						from _then in SqlToken ("then")
						from _inst in PInstructionRefST.Get.AtLeastOnce ()
						select _inst
					).AtLeastOnce ()
					select _blocks
						.SelectMany (b => b)
						.SelectMany (b => b)
						.ToArray ()
				;

			var PBeginEndST =
					from _1 in SqlToken ("begin")
					from inst in PInstructionRefST.Get.Many ()
					from exc in PExceptionBlockST.Optional ()
					from _2 in SqlToken ("end")
					select inst
						.SelectMany (i => i)
						.ConcatIfNotNull (exc.GetOrDefault ())
						.ToArray ()
				;

			var PInstructionST =
					from body in
						(
							from drs in
								// open-for-select
								PDataReturnStatementST.Select (s => s?.ToStatement ())
									. Or (PCreateTempTableST.Select (ctt => new SStatement (null, rc =>
									{
										var TempTable = ctt.drs.GetTable (rc, true);
										return new RequestContext (rc, new Dictionary<string, ITable> { [ctt.name.Value] = TempTable });
									})))
									.Or (
										(
											// variable assignment
											from _1 in PColumnNameLST
											from _2 in AnyTokenST (":=", "=")
											from _3 in PExpressionRefST.Get
											select 0
										)
										.Or (PSelectFullST.Return (0))
										.Or (SqlToken ("null").Return (0))
										.Or (PInsertFullST.Return (0))
										.Or (PDeleteFullST.Return (0))
										.Or (PUpdateFullST.Return (0))
										.Or (PTruncateFullST)
										.Or (
											// https://www.postgresql.org/docs/current/plpgsql-errors-and-messages.html
											from _r in SqlToken ("raise")
											from _l in AnyTokenST ("debug", "log", "info", "notice", "warning",
												"exception").Optional ()
											from _p in PExpressionRefST.Get.CommaDelimitedST (true)
											from _u in
											(
												from kw in SqlToken ("using")
												from opts in
												(
													from _n in PAlphaNumericOrQuotedLST
													from _eq in SqlToken ("=")
													from _p in PExpressionRefST.Get
													select 0
												).CommaDelimitedST ()
												select 0
											).Optional ()
											select 0
										)
										.Or
										(
											// https://www.postgresql.org/docs/current/plpgsql-statements.html#PLPGSQL-STATEMENTS-DIAGNOSTICS
											// GET [ CURRENT | STACKED ] DIAGNOSTICS variable { = | := } item [ , ... ]
											from _g in SqlToken ("get")
											from _q in AnyTokenST ("current", "stacked").Optional ()
											from _d in SqlToken ("diagnostics")
											from _items in
											(
												from _v in PColumnNameLST
												from _eq in AnyTokenST (":=", "=")
												from _i in PColumnNameLST
												select 0
											).CommaDelimitedST ()
											select 0
										)
										.Or
										(
											from _1 in SqlToken ("return")
											from _2 in PExpressionRefST.Get.Optional ()
											select 0
										)
										.Or
										(
											from _1 in SqlToken ("call")
											from _2 in PQualifiedIdentifierLST
											from _3 in PExpressionRefST.Get.CommaDelimitedST (true).InParentsST ()
											select 0
										)
										.Or
										(
											from _1 in SqlToken ("fetch")
											from _2 in AnyTokenST ("next", "prior", "first", "last", "all")
												.Or (PExpressionRefST.Get.Futile ())	// count
												.Or (AnyTokenST ("absolute", "relative").Then (w => PExpressionRefST.Get.Futile ()))
												.Or (AnyTokenST ("forward", "backward").Then (w => PInteger.SqlToken ().Or (SqlToken ("all")).Optional ().Futile () ))
											from _3 in AnyTokenST ("from", "in")
											from _4 in PColumnNameLST
											from _5 in AnyTokenST ("into")
											from _6 in PColumnNameLST
											select 0
										)
										.Or (PPerformST)
										.Or (GetCase (PInstructionRefST.Get).Return (0))
										.Select (n => DataReturnStatement.VoidStatement)
									)
							select drs.ToTrivialArray ()
						)
						.Or
						(
							from _1 in SqlToken ("if")
							from _2 in PExpressionRefST.Get
							from _3 in SqlToken ("then")
							from ThenIns in PInstructionRefST.Get.Many ()
							from ElsifC in
							(
								from _1 in AnyTokenST ("elsif", "elseif")
								from _2 in PExpressionRefST.Get
								from _3 in SqlToken ("then")
								from ins in PInstructionRefST.Get.AtLeastOnce ()
								select ins
							).Many ()
							from ElseC in
							(
								from _1 in SqlToken ("else")
								from ins in PInstructionRefST.Get.AtLeastOnce ()
								select ins
							).Optional ()
							from _4 in AnyTokenST ("end if")
							select ThenIns
								.Concat (ElsifC.SelectMany (e => e))
								.ConcatIfNotNull (ElseC.GetOrDefault ())
								.SelectMany (e => e)
								.ToArray ()
						)
						.Or (PBeginEndST)
						.Or (PLoopExST)
					from _ in SqlToken (";")
					select body
				;

			PInstructionRefST.Parser = PInstructionST;

			// procedure
			PProcedureST =
					from declare in
					(
						from _1 in SqlToken ("declare")
						from vars in
						(
							from name in PColumnNameLST
							from type in PTypeST
							from init in
							(
								from _1 in AnyTokenST (":=", "=")
								from _2 in PExpressionRefST.Get
								select 0
							).Optional ()
							from _2 in SqlToken (";")
							select type.Value.key != null
								? new NamedTyped (name, type.Select (t => t.key))
								: throw new InvalidOperationException ("Type of variable " + name + " (" + type.Value.given_as + ") is not supported")
						).Many ()
						select vars.ToArray ()
					).Optional ()
					from body in PBeginEndST
					select new SProcedure (declare.GetOrElse (new NamedTyped[0]), body)
				;
		}

		protected void BuildWordCache (string SourceCode)
		{
			WordsCache = new Dictionary<int, string> ();

			int Pos = -1;
			int WordStartPos = -1;
			bool IsWord = false;
			bool IsStartedWithDigit = false;
			bool HasUppercase = false;

			foreach (var c in SourceCode.Concat (' '.ToTrivialArray ()))
			{
				++Pos;
				bool IsCapital = c >= 'A' && c <= 'Z';
				bool IsLowercaseOrSymbol = c >= 'a' && c <= 'z' || c == '_';
				bool IsDigit = c >= '0' && c <= '9';

				if (IsCapital || IsLowercaseOrSymbol || IsDigit)
				{
					if (!IsWord)
					{
						IsWord = true;
						WordStartPos = Pos;
						IsStartedWithDigit = IsDigit;
						HasUppercase = false;
					}

					HasUppercase |= IsCapital;
				}
				else
				{
					if (IsWord)
					{
						if (!IsStartedWithDigit)
						{
							string Word = SourceCode[WordStartPos..Pos];
							if (HasUppercase)
							{
								Word = Word.ToLower ();
							}

							WordsCache[WordStartPos] = Word;
						}

						WordStartPos = -1;
						IsWord = false;
						IsStartedWithDigit = false;
						HasUppercase = false;
					}
				}
			}
		}

		public Module Run ()
		{
			return Run (new VoidCache (), null);
		}

		public Module Run (IProcedureStateCache Cache, string DatabaseDataLayoutHash)
		{
			// The report describes one run, and so does its failure list.
			Failures.Clear ();

			bool IsDebugging = false;
			if (IsDebugging)
			{
				// DEBUG
				//string TestProc = @"BEGIN END";
				while (true)
				{
					string TestProc = System.IO.File.ReadAllText ("debug_procedure.sql").Trim ().TrimEnd (';');

					if (string.IsNullOrWhiteSpace (TestProc))
					{
						break;
					}

					try
					{
						BuildWordCache (TestProc);
						(
							from _1 in PProcedureST
							from _2 in SqlToken ("~")
							select _1
						).Parse (TestProc + "~");

						break;
					}
					catch (Exception)
					{
						Debugger.Break ();
					}
				}
			}

			// parse all procedures
			Module ModuleReport = new Module { Procedures = new List<Datasets.Procedure> () };

			// find overloads
			var OverloadNames = DatabaseContext.ProceduresDict.Values.ToLookup (p => p.Schema + '.' + p.Name);

			foreach (var grp in OverloadNames)
			{
				string ProcDisplayName = grp.Key;

				if (grp.Count () > 1)
				{
					// here: handle overloads
					string Message = $"\"{ProcDisplayName}\" skipped: overloaded procedure";
					Console.WriteLine (Message);
					Failures.Add (new ProcedureFailure (ProcDisplayName, "overloaded procedure", Message));
					continue;
				}

				var proc = grp.First ();

				if (proc.Arguments.Any (a => a.Type == null))
				{
					// here: handle table types
					string Message = $"{ProcDisplayName} failed: unknown argument type";
					Console.WriteLine (Message);
					Failures.Add (new ProcedureFailure (ProcDisplayName, "unknown argument type", Message));
					continue;
				}

				// Calculate procedure hash and check cache
				string ProcedureHash = HashUtils.ComputeProcedureHash (proc);
				string ProcKey = DatabaseDataLayoutHash != null
					? HashUtils.ComputeProcKey (HashUtils.AnalyzerHash, DatabaseDataLayoutHash,
						ProcedureHash)
					: null;

				// The key describes the procedure's own source, the data layout and the
				// analyzer. The signatures of the functions the procedure calls are the
				// remaining input, and they are only known once the body has been parsed --
				// so they travel inside the entry and are replayed against the database here.
				if (ProcKey != null
				    && Cache.TryGet (ProcKey, out CachedAnalysis Cached)
				    && Cached.MatchesCallees (DatabaseContext))
				{
					// Restore PSqlType references for cached procedure
					RestorePSqlTypes (Cached.Procedure);
					ModuleReport.Procedures.Add (Cached.Procedure);
					continue;
				}

				var ProcedureReport = new Datasets.Procedure
				{
					Schema = proc.Schema,
					Name = proc.Name,
					Arguments = proc.Arguments.Select (a =>
						new Datasets.Argument
						{
							Name = a.Name.Value,
							Type = a.Type.Value.ToString (),
							PSqlType = a.Type.Value,
							IsOut = a.Direction == Argument.DirectionType.InOut
						}).ToList (),
					ResultSets = new List<ResultSet> ()
				};

				try
				{
					// build word cache
					BuildWordCache (proc.SourceCode);

					// The high-water mark is per-procedure; without this a
					// failure would be described against the furthest point reached in
					// some EARLIER procedure.
					ParseProgress.Reset ();

					//
					var Parse = PProcedureST.Parse (proc.SourceCode);

					var VarNames = Parse.vars.ToDictionary (v => v.Name.Value);
					ModuleContext mcProc = new ModuleContext (
						proc.Name,
						DatabaseContext,
						Parse.vars
							.Concat (proc.Arguments
								// here: issue warning for duplicate names
								.Where (a => !VarNames.ContainsKey (a.Name.Value))
							)
							.ToDictionary (v => v.Name.Value)
					);

					RequestContext rcProc = new RequestContext (mcProc);

					// to make sure each name is only taken once
					Dictionary<string, ResultSet> ResultSetsDict = new Dictionary<string, ResultSet> ();

					foreach (var st in Parse.body
						         .Where (s => s != null)
					        )
					{
						// modify context
						if (st.RequestContextUpdater != null)
						{
							rcProc = st.RequestContextUpdater (rcProc);
						}

						// get data
						if (st.DataReturnStatement != null)
						{
							NamedDataReturn Set = st.DataReturnStatement.GetResult (rcProc);

							if (Set.Table.Ambiguities.Count > 0)
							{
								throw new AmbiguityException (ProcDisplayName, Set.Name ?? "???",
									Set.Table.Ambiguities);
							}

							ResultSet ResultSetReport;
							if (ResultSetsDict.TryGetValue (Set.Name, out ResultSetReport))
							{
								if (ResultSetReport.Comments.Count == 0)
								{
									ResultSetReport.Comments = Set.Comments.ToList ();
								}
							}
							else
							{
								// The report has no way to mark one column as unknown, so a
								// column without a type takes the whole procedure with it. A
								// wrapper method carrying a made-up type is worse than a
								// missing one: the missing one is what the exit code reports.
								var Untyped = Set.Table.Columns
									.FirstOrDefault (c => c.Type?.Value == null);

								if (Untyped != null)
								{
									throw new UntypedColumnException (ProcDisplayName,
										Set.Name ?? "???", Untyped.Name?.Value ?? "???",
										mcProc.UnresolvedFunctions,
										mcProc.FunctionsWithUnmappedReturnType);
								}

								ResultSetReport = new ResultSet
								{
									Name = Set.Name,
									Comments = Set.Comments.ToList (),
									Columns = Set.Table.Columns.Select (c => new Column
									{
										Name = c.Name.Value,
										Type = c.Type.Value.ToString (),
										PSqlType = c.Type.Value
									}).ToList ()
								};

								ResultSetsDict[Set.Name] = ResultSetReport;

								ProcedureReport.ResultSets.Add (ResultSetReport);
							}
						}
					}

					// Store in cache
					if (ProcKey != null)
					{
						Cache.Store (ProcKey, new CachedAnalysis
						{
							Procedure = ProcedureReport,
							CalleeSignatures = mcProc.CalleeSignatures.ToList ()
						});
					}

					ModuleReport.Procedures.Add (ProcedureReport);
				}
				catch (AmbiguityException ex)
				{
					Console.WriteLine (ex.Message);
					Failures.Add (new ProcedureFailure (ProcDisplayName, "ambiguity", ex.Message));
				}
				catch (ParseException ex)
				{
					// Sprache's own message names where the failing ALTERNATIVE started,
					// which for a statement list is the head of the statement rather than
					// the construct inside it that is actually unsupported. Keep it -- it
					// is still the enclosing context -- but lead the reader to the
					// high-water mark, which is where the problem really is.
					Console.WriteLine ($"Parsing failed at procedure \"{ProcDisplayName}\": {ex.Message}");
					Failures.Add (new ProcedureFailure (ProcDisplayName, "parsing failed", ex.Message));

					string Progress = ParseProgress.Describe (proc.SourceCode);
					if (Progress != null)
					{
						Console.WriteLine (Progress);
					}
				}
				catch (UntypedColumnException ex)
				{
					Console.WriteLine (ex.Message);

					// Both actionable causes get a kind of its own, because the end-of-run
					// tally is read on its own and the two are fixed in different places.
					// Without either, all that is known is that the column has no type.
					string[] Named = ex.UnresolvedFunctions
						.Concat (ex.FunctionsWithUnmappedReturnType)
						.ToArray ();

					Failures.Add (new ProcedureFailure (ProcDisplayName,
						ex.UnresolvedFunctions.Count > 0 ? "unresolved function"
							: ex.FunctionsWithUnmappedReturnType.Count > 0 ? "unmapped return type"
							: "untyped column",
						ex.Message,
						Named.Length > 0
							? string.Join (", ", Named.Select (s => '"' + s + '"'))
							: null));
				}
				catch (Exception ex)
				{
					Console.WriteLine ($"Unknown issue at procedure \"{ProcDisplayName}\": {ex.Message}");
					Failures.Add (new ProcedureFailure (ProcDisplayName, "unknown issue", ex.Message));
				}
			}

			PSqlType[] DirectlyUsedTypes = ModuleReport.Procedures
					.Select (p => p.Arguments.Select (a => a.PSqlType)
						.Concat (p.ResultSets.Select (rs => rs.Columns.Select (c => c.PSqlType)).SelectMany (t => t))
					)
					.SelectMany (t => t)
					.Distinct (t => t.Display)
					.ToArray ()
				;

			PSqlType[] UsedCustomTypes = DirectlyUsedTypes
					.Select (t => t.BaseType)
					.Where (t => t.IsCustom)
					.Distinct (t => t.Display)
					.ToArray ()
				;

			// include types used indirectly, from properties, by recursion
			while (true)
			{
				var UsedTypesDict = UsedCustomTypes.ToDictionary (t => t.ToString ());
				var ToAdd = UsedCustomTypes
						.Where (t => t.Properties != null)
						.SelectMany (t => t.Properties)
						.Select (p => p.Type.BaseType)
						.Where (t => t.IsCustom)
						.Distinct (t => t.Display)
						.Where (t => !UsedTypesDict.ContainsKey (t.ToString ()))
						.ToArray ()
					;

				if (ToAdd.Length == 0)
				{
					break;
				}

				UsedCustomTypes = UsedCustomTypes
						.Concat (ToAdd)
						.ToArray ()
					;
			}

			// sort
			UsedCustomTypes = UsedCustomTypes
					.OrderBy (t => t.Schema)
					.ThenBy (t => t.OwnName)
					.ToArray ()
				;

			ModuleReport.Procedures = ModuleReport.Procedures
					.OrderBy (p => p.Schema)
					.ThenBy (p => p.Name)
					.ToList ()
				;

			ModuleReport.Types = UsedCustomTypes
					.Select (t => new SqlType (t))
					.ToList ()
				;

			return ModuleReport;
		}

		protected void RestorePSqlTypes (Datasets.Procedure Procedure)
		{
			// Restore PSqlType references from Type strings after cache deserialization
			foreach (var arg in Procedure.Arguments)
			{
				if (arg.PSqlType == null && !string.IsNullOrEmpty (arg.Type))
				{
					arg.PSqlType = DatabaseContext.TypeMap.GetTypeForName (arg.Type);
				}
			}

			foreach (var rs in Procedure.ResultSets)
			{
				foreach (var col in rs.Columns)
				{
					if (col.PSqlType == null && !string.IsNullOrEmpty (col.Type))
					{
						col.PSqlType = DatabaseContext.TypeMap.GetTypeForName (col.Type);
					}
				}
			}
		}
	}
}
