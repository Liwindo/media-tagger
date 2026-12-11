<?php

declare(strict_types=1);

namespace OCA\Medientagger\Db;

/**
 * Data access for the private descriptions: one sentence per user and file that the desktop app wrote about what the
 * image shows. Same rows, search form and rules as the image texts (TextMapper), in a table of its own, so that the
 * desktop app can replace either one without touching the other.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class DescriptionMapper extends TextMapper {
	public const string TABLE = 'medientagger_descriptions';
}
