using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.IptvHub.Configuration;
using Jellyfin.Plugin.IptvHub.Models;

namespace Jellyfin.Plugin.IptvHub.Services;

/// <summary>
/// Parent/child relationships between custom categories. A missing or empty
/// <see cref="CustomCategory.ParentId"/> means the category is top-level.
/// </summary>
public static class CategoryTree
{
    /// <summary>Normalizes a parent id; blank values become top-level.</summary>
    /// <param name="parentId">Raw parent id.</param>
    /// <returns>Trimmed id, or empty for top-level.</returns>
    public static string NormalizeParentId(string? parentId)
        => string.IsNullOrWhiteSpace(parentId) ? string.Empty : parentId.Trim();

    /// <summary>
    /// Clears missing, self, and cyclic parent links so every category has a usable parent.
    /// </summary>
    /// <param name="categories">Categories to repair in place.</param>
    /// <returns>Whether any parent link changed.</returns>
    public static bool Sanitize(IList<CustomCategory> categories)
    {
        var changed = false;
        foreach (var cat in categories)
        {
            var normalized = NormalizeParentId(cat.ParentId);
            if (!string.Equals(cat.ParentId ?? string.Empty, normalized, StringComparison.Ordinal))
            {
                cat.ParentId = normalized;
                changed = true;
            }
        }

        var byId = Index(categories);
        foreach (var cat in categories)
        {
            var parent = cat.ParentId;
            if (parent.Length == 0)
            {
                continue;
            }

            if (parent == cat.Id || !byId.ContainsKey(parent) || CreatesCycle(cat.Id, parent, byId))
            {
                cat.ParentId = string.Empty;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>Indexes categories by id; the first entry wins if ids collide.</summary>
    /// <param name="categories">Categories.</param>
    /// <returns>Id to category.</returns>
    public static Dictionary<string, CustomCategory> Index(IEnumerable<CustomCategory> categories)
        => categories.Where(c => !string.IsNullOrEmpty(c.Id))
            .GroupBy(c => c.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    /// <summary>
    /// Whether assigning <paramref name="proposedParentId"/> as the parent of
    /// <paramref name="categoryId"/> would create a cycle.
    /// </summary>
    /// <param name="categoryId">Category being reparented.</param>
    /// <param name="proposedParentId">Candidate parent.</param>
    /// <param name="byId">Category index.</param>
    /// <returns>True when the assignment is unsafe.</returns>
    public static bool CreatesCycle(string categoryId, string proposedParentId, IReadOnlyDictionary<string, CustomCategory> byId)
    {
        var parent = NormalizeParentId(proposedParentId);
        if (parent.Length == 0)
        {
            return false;
        }

        if (parent == categoryId)
        {
            return true;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = parent;
        while (current.Length > 0)
        {
            if (current == categoryId || !seen.Add(current))
            {
                return true;
            }

            if (!byId.TryGetValue(current, out var node))
            {
                return false;
            }

            current = NormalizeParentId(node.ParentId);
        }

        return false;
    }

    /// <summary>Whether <paramref name="candidateId"/> sits under <paramref name="ancestorId"/>.</summary>
    /// <param name="candidateId">Possible descendant.</param>
    /// <param name="ancestorId">Possible ancestor.</param>
    /// <param name="byId">Category index.</param>
    /// <returns>True when candidate is a strict descendant of ancestor.</returns>
    public static bool IsDescendantOf(string candidateId, string ancestorId, IReadOnlyDictionary<string, CustomCategory> byId)
    {
        if (string.IsNullOrEmpty(candidateId) || string.IsNullOrEmpty(ancestorId) || candidateId == ancestorId)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = candidateId;
        while (byId.TryGetValue(current, out var node))
        {
            var parent = NormalizeParentId(node.ParentId);
            if (parent.Length == 0 || !seen.Add(parent))
            {
                return false;
            }

            if (parent == ancestorId)
            {
                return true;
            }

            current = parent;
        }

        return false;
    }

    /// <summary>Ids of every nested descendant of <paramref name="categoryId"/>.</summary>
    /// <param name="categoryId">Ancestor category.</param>
    /// <param name="categories">All categories.</param>
    /// <returns>Descendant ids, excluding the ancestor itself.</returns>
    public static IReadOnlyList<string> DescendantIds(string categoryId, IEnumerable<CustomCategory> categories)
    {
        var byParent = categories
            .GroupBy(c => NormalizeParentId(c.ParentId), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var result = new List<string>();
        var stack = new Stack<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { categoryId };
        stack.Push(categoryId);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!byParent.TryGetValue(id, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                if (seen.Add(child.Id))
                {
                    result.Add(child.Id);
                    stack.Push(child.Id);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// A category is hidden from browsing when it is hidden itself or any ancestor is hidden.
    /// </summary>
    /// <param name="category">Category.</param>
    /// <param name="byId">Category index.</param>
    /// <returns>True when the category must not appear in channel browsing.</returns>
    public static bool IsEffectivelyHidden(CustomCategory category, IReadOnlyDictionary<string, CustomCategory> byId)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        CustomCategory? current = category;
        while (current is not null)
        {
            if (current.Hidden)
            {
                return true;
            }

            if (!seen.Add(current.Id))
            {
                return true;
            }

            var parent = NormalizeParentId(current.ParentId);
            if (parent.Length == 0 || !byId.TryGetValue(parent, out current))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Moves direct children of <paramref name="removedId"/> to <paramref name="newParentId"/>.
    /// </summary>
    /// <param name="categories">Categories to update.</param>
    /// <param name="removedId">Category being deleted or merged away.</param>
    /// <param name="newParentId">Parent to assign; empty for top-level.</param>
    public static void ReparentChildren(IList<CustomCategory> categories, string removedId, string? newParentId)
    {
        var parent = NormalizeParentId(newParentId);
        if (parent == removedId)
        {
            parent = string.Empty;
        }

        foreach (var cat in categories)
        {
            if (NormalizeParentId(cat.ParentId) != removedId)
            {
                continue;
            }

            cat.ParentId = parent == cat.Id ? string.Empty : parent;
        }
    }

    /// <summary>
    /// Visible channels that belong to the category or any descendant.
    /// </summary>
    /// <param name="categoryId">Category.</param>
    /// <param name="channels">Channels after overrides.</param>
    /// <param name="categories">All categories.</param>
    /// <returns>Distinct visible channel count, including descendants.</returns>
    public static int InclusiveChannelCount(string categoryId, IEnumerable<IptvChannel> channels, IEnumerable<CustomCategory> categories)
    {
        var ids = new HashSet<string>(DescendantIds(categoryId, categories), StringComparer.Ordinal) { categoryId };
        return channels.Count(c => !c.Hidden && c.CategoryIds.Any(ids.Contains));
    }

    /// <summary>Whether the category has no usable parent and should appear at the channel root.</summary>
    /// <param name="category">Category.</param>
    /// <param name="byId">Category index.</param>
    /// <returns>True for top-level categories.</returns>
    public static bool IsTopLevel(CustomCategory category, IReadOnlyDictionary<string, CustomCategory> byId)
    {
        var parent = NormalizeParentId(category.ParentId);
        return parent.Length == 0 || parent == category.Id || !byId.ContainsKey(parent);
    }
}
