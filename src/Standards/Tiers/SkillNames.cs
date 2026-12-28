using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>
/// Gives a tier's skills the names a repository knows them by. A tier's source names its skills
/// without a prefix, so that it names no organisation, and each repository says in
/// eng/data/agent-standards.json which prefix it uses.
/// </summary>
/// <remarks>
/// A tier's text names a skill in three ways, and each is renamed: a link to it, as
/// <c>[create-pr](../create-pr/SKILL.md)</c>; a path into a skills folder, as
/// <c>.agents/skills/create-pr/SKILL.md</c>; and the file a repository adds its own steps in, as
/// <c>docs/agents/skills/create-pr.md</c>. The same words anywhere else are left alone, because
/// "code-review" is not always the skill.
/// </remarks>
internal sealed class SkillNames
{
    private readonly string _prefix;
    private readonly Regex? _mentions;

    public SkillNames(TierManifest tier)
    {
        _prefix = tier.SkillPrefix;
        if (_prefix.Length > 0 && tier.Skills.Count > 0)
        {
            var names = string.Join('|', tier.Skills.Select(skill => Regex.Escape(skill.Source)));
            _mentions = new Regex($@"(?<=\[)(?<name>{names})(?=\]\((?:[^)\s]*/)?\k<name>(?:/|\.md))|(?<=\.\./|skills/)(?:{names})(?=/|\.md)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>A tier's text with each mention of one of its skills renamed.</summary>
    public string Apply(string text) => _mentions?.Replace(text, match => _prefix + match.Value) ?? text;

    /// <summary>A skill's front matter, naming it as a repository knows it.</summary>
    public string Name(string frontMatter, string skill)
    {
        if (_prefix.Length == 0)
        {
            return frontMatter;
        }

        var line = new Regex($@"(?m)^name: {Regex.Escape(skill)}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        return line.IsMatch(frontMatter)
            ? line.Replace(frontMatter, $"name: {_prefix}{skill}", 1)
            : throw new AgentStandardsException($"The skill {skill} does not name itself in its front matter, as 'name: {skill}'.");
    }
}
