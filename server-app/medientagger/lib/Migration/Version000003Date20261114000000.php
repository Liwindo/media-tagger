<?php

declare(strict_types=1);

namespace OCA\Medientagger\Migration;

use Closure;
use OCP\DB\ISchemaWrapper;
use OCP\DB\Types;
use OCP\Migration\IOutput;
use OCP\Migration\SimpleMigrationStep;

/**
 * Private image texts (0.4.0): the text the desktop app read in an image, at most one row per user and file.
 * Rows are always scoped by user_id, like the tags.
 */
final class Version000003Date20261114000000 extends SimpleMigrationStep {
	#[\Override]
	public function changeSchema(IOutput $output, Closure $schemaClosure, array $options): ?ISchemaWrapper {
		/** @var ISchemaWrapper $schema */
		$schema = $schemaClosure();

		if ($schema->hasTable('medientagger_texts')) {
			return null;
		}

		$table = $schema->createTable('medientagger_texts');
		$table->addColumn('id', Types::BIGINT, ['autoincrement' => true, 'notnull' => true, 'unsigned' => true]);
		$table->addColumn('user_id', Types::STRING, ['notnull' => true, 'length' => 64]);
		$table->addColumn('file_id', Types::BIGINT, ['notnull' => true, 'unsigned' => true]);
		// The text as read (lines kept) and its search form (lowercase words, space-padded: see TextValidator).
		// Nullable without default: Nextcloud rejects NotNull columns with '' as default (Oracle), the app never writes null.
		$table->addColumn('text', Types::TEXT, ['notnull' => false]);
		$table->addColumn('text_lc', Types::TEXT, ['notnull' => false]);
		$table->addColumn('updated_at', Types::BIGINT, ['notnull' => true, 'unsigned' => true]);

		$table->setPrimaryKey(['id']);
		$table->addUniqueIndex(['user_id', 'file_id'], 'medientagger_txt_uniq');
		$table->addIndex(['file_id'], 'medientagger_txt_file');

		return $schema;
	}
}
