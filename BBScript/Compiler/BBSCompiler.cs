using System.Collections.Immutable;
using System.Text;
using BBScript.Config;
using Pidgin;
using Pidgin.Comment;
using static Pidgin.Parser;
using static Pidgin.Parser<char>;

namespace BBScript.Compiler;

public static class BBSCompiler
{
    static Parser<char, T> Tok<T>(Parser<char, T> p)
        => Try(p).Before(SkipWhitespaces);

    static Parser<char, char> Tok(char value) => Tok(Char(value));
    static Parser<char, string> Tok(string value) => Tok(String(value));

    private static Parser<char, T> Args<T>(Parser<char, T> parser)
        => parser.Between(Tok("("), Tok(")"));

    private static readonly Parser<char, char> _semicolon = Tok(';');
    private static readonly Parser<char, char> _quote = Tok('"');

    private static readonly Parser<char, Unit> _skipWhitespaceAndComments = CommentParser
        .SkipBlockComment(String("/*"), String("*/"))
        .Or(CommentParser.SkipLineComment(String("//")))
        .Or(CommentParser.SkipNestedBlockComment(String("/*"), String("*/")))
        .Or(Whitespace.IgnoreResult())
        .SkipMany();

    private static readonly Parser<char, BBS> _string =
        Token(c => c != '"')
            .ManyString()
            .Between(_quote)
            .Select<BBS>(value => new BBSStrExpr(value))
            .Labelled("string");

    private static readonly Parser<char, BBS> _int
        = Tok(Num)
            .Select<BBS>(value => new BBSIntExpr(value))
            .Labelled("integer");

    private static readonly Parser<char, BBS> _hex
        = Tok("0x")
            .Then(Tok(HexNum))
            .Select<BBS>(value => new BBSHexExpr(value))
            .Labelled("hexadecimal");

    private static readonly Parser<char, BBS> _bool
        = Tok("true")
            .Or(Tok("false"))
            .Select<BBS>(value => new BBSBoolExpr(bool.Parse(value)))
            .Labelled("boolean");

    private static readonly Parser<char, BBS> _enum =
        Tok(LetterOrDigit.Or(Tok('_')).ManyString())
            .Select<BBS>(name => new BBSEnumExpr(name))
            .Labelled("enumeration");

    private static readonly Parser<char, BBS> _arg =
        _string.Or(_hex).Or(_int).Or(_bool).Or(_enum)
            .Labelled("argument");

    private static readonly Parser<char, BBSInst> _inst =
        Tok(LetterOrDigit.Or(Tok('_')).ManyString())
            .Then(Args(_arg.Separated(Tok(",")).Select(args => args.ToArray())),
                (name, args) => new BBSInst(name, args))
            .Before(_semicolon)
            .Labelled("instruction");

    private static readonly Parser<char, BBSInst[]> _bbs =
        from _ in _skipWhitespaceAndComments
        from insts in _inst.Many()
        select insts.ToArray();

    private static uint ActionHash(string str)
    {
        uint hash = 0;
        foreach (var c in str)
        {
            var b = (byte)c;
            if (c >= 'a')
            {
                b -= 0x20;
            }

            hash = hash * 0x1f + b;
        }

        return hash;
    }
    
    public static byte[] Compile(string source, bool bigEndian = false)
    {
        var bbs = ParseOrThrow(source);

        var context = new CompilerContext();
        if (BBSConfig.Instance.JumpTableEntries != null)
        {
            foreach (var jumpTableEntry in BBSConfig.Instance.JumpTableEntries)
            {
                context.JumpEntryTable[jumpTableEntry] = new Dictionary<int, string>();
            }
        }
        foreach (var inst in bbs)
        {
            inst.Compile(context, bigEndian);
        }

        var output = new List<byte>();

        if (BBSConfig.Instance.MTFS)
        {
            var magic = BitConverter.GetBytes(542327362).ToList();
            if (bigEndian) magic.Reverse();
            output.AddRange(magic);

            var versionMajor = BitConverter.GetBytes(BBSConfig.Instance.MTFSVersionMajor).ToList();
            if (bigEndian) versionMajor.Reverse();
            output.AddRange(versionMajor);

            var versionMinor = BitConverter.GetBytes(BBSConfig.Instance.MTFSVersionMinor).ToList();
            if (bigEndian) versionMinor.Reverse();
            output.AddRange(versionMinor);

            output.AddRange(new byte[20]);

            int idx = 0;
            long offset = 64;

            foreach (var jumpEntryTable in context.JumpEntryTable.Values)
            {
                var idxList = BitConverter.GetBytes(idx).ToList();
                if (bigEndian) idxList.Reverse();
                output.AddRange(idxList);
                var count = BitConverter.GetBytes(jumpEntryTable.Count).ToList();
                if (bigEndian) count.Reverse();
                output.AddRange(count);
                var offsetList = BitConverter.GetBytes(offset).ToList();
                if (bigEndian) offsetList.Reverse();
                output.AddRange(offsetList);
                offset += jumpEntryTable.Count * 8;
                idx++;
            }

            var scriptOffset = 64 + context.JumpEntryTable.Values.Sum(jet => jet.Count) * 8;
            
            foreach (var jumpEntryTable in context.JumpEntryTable.Values)
            {
                var hashedEntryTable = jumpEntryTable.ToImmutableSortedDictionary(
                    kvp => ActionHash(kvp.Value),
                    kvp => kvp.Key
                );
                foreach (var jumpEntry in hashedEntryTable)
                {
                    var hash = BitConverter.GetBytes(jumpEntry.Key).ToList();
                    if (bigEndian) hash.Reverse();
                    output.AddRange(hash);
                    var offsetList = BitConverter.GetBytes(jumpEntry.Value + scriptOffset).ToList();
                    if (bigEndian) offsetList.Reverse();
                    output.AddRange(offsetList);
                }
            }
        }
        else
        {
            foreach (var jumpEntryTable in context.JumpEntryTable.Values)
            {
                var entryCount = BitConverter.GetBytes(jumpEntryTable.Count).ToList();
                if (bigEndian) entryCount.Reverse();
                output.AddRange(entryCount);
                foreach (var jumpEntry in jumpEntryTable)
                {
                    output.AddRange(Encoding.ASCII.GetBytes(jumpEntry.Value));
                    for (var i = 0; i < 32 - jumpEntry.Value.Length; i++) output.Add(0);
                    var jumpEntryPos = BitConverter.GetBytes(jumpEntry.Key).ToList();
                    if (bigEndian) jumpEntryPos.Reverse();
                    output.AddRange(jumpEntryPos);
                }
            }
        }


        output.AddRange(context.Bytecode);
        return output.ToArray();
    }

    private static BBSInst[] ParseOrThrow(string source) => _bbs.ParseOrThrow(source);
}