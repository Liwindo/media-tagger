<?php

declare(strict_types=1);

namespace OCA\Medientagger\Migration;

use Closure;
use OCA\Medientagger\Db\DescriptionMapper;
use OCP\DB\ISchemaWrapper;
use OCP\DB\Types;
use OCP\Migration\IOutput;
use OCP\Migration\SimpleMigrationStep;

/**
 * Private descriptions (0.6.0): one sentence per user and file about what the image shows, written by the desktop
 * app. Same layout as the image texts (Version000003), in a table of its own; rows are always scoped by user_id.
 */
final class Version000005Date20261209000000 extends SimpleMigrationStep {
	#[\Override]
	public function changeSchema(IOutput $output, Closure $schemaClosure, array $options): ?ISchemaWrapper {
		/** @var ISchemaWrapper $schema */
		$schema = $schemaClosure();

		if ($schema->hasTable(DescriptionMapper::TABLE)) {
			return null;
		}

		$table = $schema->createTable(DescriptionMapper::TABLE);
		$table->addColumn('id', Types::BIGINT, ['autoincrement' => true, 'notnull' => true, 'unsigned' => true]);
		$table->addColumn('user_id', Types::STRING, ['notnull' => true, 'length' => 64]);
		$table->addColumn('file_id', Types::BIGINT, ['notnull' => true, 'unsigned' => true]);
		// The sentence and its search form (lowercase words, space-padded: see TextValidator).
		// Nullable without default: Nextcloud rejects NotNull columns with '' as default (Oracle), the app never writes null.
		$table->addColumn('text', Types::TEXT, ['notnull' => false]);
		$table->addColumn('text_lc', Types::TEXT, ['notnull' => false]);
		$table->addColumn('updated_at', Types::BIGINT, ['notnull' => true, 'unsigned' => true]);

		$table->setPrimaryKey(['id']);
		$table->addUniqueIndex(['user_id', 'file_id'], 'medientagger_dsc_uniq');
		$table->addIndex(['file_id'], 'medientagger_dsc_file');

		return $schema;
	}
}
