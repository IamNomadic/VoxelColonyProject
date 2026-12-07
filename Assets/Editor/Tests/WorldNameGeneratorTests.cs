using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

public class WorldNameGeneratorTests
{
    [Test]
    public void ResourcesContainAllRequestedNamesAndFitWorldNameLimit()
    {
        TextAsset descriptors = Resources.Load<TextAsset>("WorldDescriptors");
        TextAsset landmarks = Resources.Load<TextAsset>("WorldLandmarkNames");
        Assert.That(descriptors, Is.Not.Null);
        Assert.That(landmarks, Is.Not.Null);
        string[] words = descriptors.text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        string[] places = landmarks.text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.That(words.Length, Is.EqualTo(500));
        Assert.That(places.Length, Is.EqualTo(506));
        var uniquePlaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string place in places)
            Assert.That(uniquePlaces.Add(place.Trim()), Is.True, "Duplicate landmark: " + place);
        string suggestion = WorldNameGenerator.Load().Generate(new List<WorldSlot>());
        Assert.That(Array.Exists(words, word =>
            Array.Exists(places, place => suggestion == word.Trim() + " " + place.Trim())), Is.True);
        foreach (string word in words)
            foreach (string place in places)
                Assert.That(word.Trim().Length + 1 + place.Trim().Length,
                    Is.LessThanOrEqualTo(WorldLibrary.MaxWorldNameLength));
    }

    [Test]
    public void GenerateAvoidsExistingNamesAndPreviousSuggestion()
    {
        var generator = new WorldNameGenerator("Amber\nMisty\n", "Ridge\nGrove\n", new System.Random(5));
        var worlds = new List<WorldSlot>
        {
            new WorldSlot { name = "amber ridge" },
            new WorldSlot { name = "Amber Grove" },
            new WorldSlot { name = "Misty Ridge" }
        };
        Assert.That(generator.Generate(worlds), Is.EqualTo("Misty Grove"));
        Assert.Throws<InvalidOperationException>(() => generator.Generate(worlds, "Misty Grove"));
    }

    [Test]
    public void GeneratorRejectsEmptyOrInvalidPools()
    {
        Assert.Throws<InvalidOperationException>(() => new WorldNameGenerator("", "Ridge", new System.Random()));
        Assert.Throws<InvalidOperationException>(() => new WorldNameGenerator("Amber", "\r\n", new System.Random()));
        Assert.Throws<InvalidOperationException>(() => new WorldNameGenerator("Bad\tName", "Ridge", new System.Random()));
    }

    [Test]
    public void GenerateSkipsNamesOverLimit()
    {
        var generator = new WorldNameGenerator(new string('a', 60) + "\nGood", "Place", new System.Random(1));
        Assert.That(generator.Generate(new List<WorldSlot>()), Is.EqualTo("Good Place"));
        var noValidNames = new WorldNameGenerator(new string('a', 60), "Place", new System.Random(1));
        Assert.Throws<InvalidOperationException>(() => noValidNames.Generate(new List<WorldSlot>()));
    }
}
